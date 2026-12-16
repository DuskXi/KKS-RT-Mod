//! (design section 85) A reference for the liquid's drawing (2026-11-14: the offline AMPM run at 0.25 mm to compare
//! the distribution, to tune the interpolation and smoothing - the game's AMPM runs its semen at 8 mm cells, far coarser than
//! the liquid's real shapes, so its surface has to be drawn as the liquid would be): one spurt of semen (the material's
//! defaults, the coagulum) onto a floor, the same spurt at two resolutions - LIQUID_HIRES_H0 (m, default 0.00025) on level 0
//! everywhere, or at the game's (h0 2 mm, LIQUID_HIRES_LEVEL=2: 8 mm cells, as the game's layout gives the semen) - and every
//! particle's position and volume written out after LIQUID_HIRES_SECONDS (0.6) to LIQUID_HIRES_OUT (a CSV: x y z volume level,
//! metres and cubic metres, the floor at y 0, the spurt's landing at x 0 z 0) for the offline comparison
//! (kp/liquid_offline/hires_compare.py). The spurt: a column 2.3 mm in radius and 30 mm long (0.5 mL), its head 8 mm over the
//! floor, at 1.5 m/s along (0.64, -0.77, 0), as one of the game's spurts arriving; the floor a brick in every tile (y - floor).
//! LIQUID_HIRES_ADAPTIVE=1 (2026-11-14): the game's layout instead of a fixed one - its h0 (2 mm) and levels, the spurt laid
//! at level 2, and the game's controller relayouting as its worker does (ampm_rt.rs: the relayout clock, the tile
//! statistics with the wall films, the work budget, the resample), each relayout's levels printed. The position pass marks
//! (kp/liquid_offline/hires_positions.py) judge it against the 0.25 mm reference.
//! LIQUID_HIRES_FENE=lambda,eta_p,L2 (2026-11-17, item (B): its sensitivity sweep, not a fit): the FENE-P polymer
//! beside the solvent and the gel (s, Pa s, -). LIQUID_HIRES_CASE=drip: instead of the spurt, the same volume as a ball
//! hanging under a ceiling (a nipple's drop, strings when it drips): every 0.05 s how far under the ceiling the
//! liquid reaches and whether it has parted (a layer of h0 with none in it between the ceiling's liquid and the lowest).
//! At the end the fragments: the particles joined by neighbours within 1.5 lattice spacings, their count, the volume outside
//! the largest, those of fewer than 10 particles (the splash's droplets).
//! LIQUID_HIRES_CASE=bridge (2026-11-17: strings and their breaking at a sensible volume): a liquid bridge
//! between two coaxial plates 3 mm in radius, 2 mm apart (57 uL), the upper one drawn up to 8 mm apart in 50 ms and held -
//! the capillary breakup extensional rheometer's step (CaBER; Bazilevskii, Entov & Rozhkov 1990; McKinley & Tripathi 2000):
//! the filament then thins under its own surface tension, linearly for a viscous liquid, exponentially with time constant
//! 3 lambda for an elastic one, until it parts. Every 1/30 s the narrowest slice's equivalent radius between the plates and
//! whether it has parted (a slice of h0 with none in it). The plates' bricks are made again every frame while they move.
//! Not a pass / fail check: it prints the particles' count, their spread and the lowest one.

use std::io::Write as _;

use kks_ampm_ctl::{resample, resample_local, Controller, RelayoutClock, ResampleParams, TileLayout, WorkModel};
use kks_liquid::ampm::{flat_tiles, Ampm, Fene, Params, RECORD_FLOATS};
use kks_liquid::ampm_rt::{from_ctl, to_ctl, BUDGET, CONSOLIDATE_EVERY, H0, LEVELS, REALTIME, THROUGHPUT};

use crate::common::Warp;

pub fn ampm_hires() {
    use windows::Win32::Graphics::Direct3D12::*;
    let env = |k: &str| std::env::var(k).ok().and_then(|v| v.parse::<f64>().ok());
    let adaptive = std::env::var("LIQUID_HIRES_ADAPTIVE").is_ok_and(|v| v == "1");
    let h0 = if adaptive { H0 } else { env("LIQUID_HIRES_H0").unwrap_or(0.00025) };
    let level = if adaptive { 2 } else { env("LIQUID_HIRES_LEVEL").unwrap_or(0.0) as i32 };
    let seconds = env("LIQUID_HIRES_SECONDS").unwrap_or(0.6);
    let hl = h0 * f64::from(1u32 << level);
    // LIQUID_HIRES_START_LEVEL (adaptive only): the level the spurt is laid at (2 by default, as the game's layout gives it;
    // 0: sampled as the 2 mm run's, the controller then free to keep or coarsen it)
    let lam0 = if adaptive { env("LIQUID_HIRES_START_LEVEL").unwrap_or(2.0).clamp(0.0, 3.0) as i32 } else { level };
    let hs = h0 * f64::from(1u32 << lam0);
    // the floor 4 mm over the box's bottom (a cell and a half of the level's at least)
    let tile = 4.0 * h0;
    // the box, long along the spurt's way (+x): 80 mm at the reference (80 x 24 x 34 tiles of 1 mm, within the 65535 the
    // requests' room allows), 32 cells of the level along it otherwise (the 8 mm runs slid 80 - 100 mm). (2026-11-14: in 52 mm
    // boxes every run but the 8 mm ones ended against the +x wall)
    let drip = std::env::var("LIQUID_HIRES_CASE").is_ok_and(|v| v == "drip");
    let bridge = std::env::var("LIQUID_HIRES_CASE").is_ok_and(|v| v == "bridge");
    let mut span = if bridge {
        [0.016f64.max(8.0 * hl), 0.024f64.max(8.0 * hl), 0.016f64.max(8.0 * hl)]
    } else if drip {
        [0.024f64.max(8.0 * hl), 0.072f64.max(24.0 * hl), 0.024f64.max(8.0 * hl)]
    } else {
        [0.080f64.max(32.0 * hl), 0.024f64.max(8.0 * hl), 0.034f64.max(16.0 * hl)]
    };
    // LIQUID_HIRES_SPAN=x,y,z (mm): another box (the reference's requests allow 65535 tiles of 4 h0: 120,24,22 at 0.25 mm)
    if let Ok(v) = std::env::var("LIQUID_HIRES_SPAN") {
        let f: Vec<f64> = v.split(',').filter_map(|x| x.trim().parse::<f64>().ok()).collect();
        if f.len() == 3 {
            span = [f[0] * 1e-3, f[1] * 1e-3, f[2] * 1e-3];
        }
    }
    let nt = [(span[0] / tile).ceil() as i32, (span[1] / tile).ceil() as i32, (span[2] / tile).ceil() as i32];
    // LIQUID_HIRES_K: the levels above the finest (0 for the fixed level-0 runs, 3 otherwise; 3 with level 0: the game's
    // three levels over a layout all at the finest - the multi-level engine without any coarse tile)
    let kk = env("LIQUID_HIRES_K").map_or(if level == 0 && !adaptive { 0 } else { 3 }, |v| v.clamp(0.0, 3.0) as i32);
    let m = 1 << kk;
    let nt = [nt[0] + (m - nt[0] % m) % m, nt[1] + (m - nt[1] % m) % m, nt[2] + (m - nt[2] % m) % m];
    let tiles = (nt[0] * nt[1] * nt[2]) as usize;
    let floor_y = (0.004f64).max(1.5 * hl);
    // the landing point (the CSV's origin): 22 mm from the box's -x face, the spurt's way (+x) open for the rest (30 mm in
    // the reference's 52 mm box). (2026-11-14: landing at the box's middle, the 2 mm runs' liquid slid into the box's +x
    // wall, 26 - 32 mm out, and lay there: their extent was the wall's, not the liquid's)
    let mid = if drip || bridge {
        [0.5 * f64::from(nt[0]) * tile, 0.0, 0.5 * f64::from(nt[2]) * tile]
    } else {
        [0.022f64.min(0.5 * f64::from(nt[0]) * tile), 0.0, 0.5 * f64::from(nt[2]) * tile]
    };
    // the drip's ceiling: 4 mm under the box's top (the solid above it)
    let ceil_y = f64::from(nt[1]) * tile - floor_y;
    println!(
        "hires: h0 {:.3} mm, level {level} ({:.2} mm cells){}, {} x {} x {} tiles, {seconds} s",
        h0 * 1e3,
        hl * 1e3,
        if adaptive { " at the start, the game's controller relayouting" } else { "" },
        nt[0],
        nt[1],
        nt[2]
    );
    let mut p = Params::default();
    p.h0 = h0;
    // one level for the reference (no 2^K rounding of the box), the game's three otherwise
    p.k = kk;
    p.ntiles = nt;
    p.semi = true;
    p.cg_iters = 16;
    // LIQUID_HIRES_CG=n (2026-11-17: does the polymer tear because 16 iterations do not converge?): the PCG's
    // iterations (at most 62: a slot of S_RZ each)
    if let Some(n) = env("LIQUID_HIRES_CG") {
        p.cg_iters = (n as u32).clamp(1, 62);
        println!("hires: {} CG iterations a substep", p.cg_iters);
    }
    let cg_n = p.cg_iters as usize;
    p.material = Some(kks_liquid::ampm::Material::default());
    // LIQUID_HIRES_MAT="tau_y_dyn=3.9,t_coag=10,xi0=0" (2026-11-18): the material's values by name
    if let Ok(t) = std::env::var("LIQUID_HIRES_MAT") {
        println!("hires: material: {}", p.apply_material_text(&t));
    }
    p.gamma = 0.06;
    p.contact_angle = Some(70.0);
    // LIQUID_HIRES_THETA=deg (2026-11-18, the grid convergence: a resting drop spreads on and on, faster on finer grids, as if
    // it wetted the floor completely): the contact angle (90: no wall term; "none": no contact model at all)
    if let Ok(v) = std::env::var("LIQUID_HIRES_THETA") {
        p.contact_angle = if v.trim() == "none" { None } else { v.trim().parse::<f64>().ok().or(Some(70.0)) };
        println!("hires: contact angle {:?}", p.contact_angle);
    }
    // LIQUID_HIRES_CSSG=1 (2026-11-18, the flattening): the surface tension on the grid (Params::css_grid)
    if std::env::var("LIQUID_HIRES_CSSG").is_ok_and(|v| v == "1") {
        p.css_grid = true;
        println!("hires: the surface tension on the grid");
    }
    p.wall_slip = Some(0.0);
    // LIQUID_HIRES_SLAVE_FLOOR (2026-11-17): the sparse nodes' slave floor (0: off; the default Params')
    if let Some(f) = env("LIQUID_HIRES_SLAVE_FLOOR") {
        p.slave_floor = f.clamp(0.0, 0.99);
    }
    // LIQUID_HIRES_MOMSHARE=0 (2026-11-17): the finish node by node as before D (Params::mom_share)
    if std::env::var("LIQUID_HIRES_MOMSHARE").is_ok_and(|v| v == "0") {
        p.mom_share = false;
        println!("hires: the finish node by node (no D)");
    }
    // LIQUID_HIRES_MOMSHARE_LIGHT=f (2026-11-17): only nodes under f of a full one share the missing momentum
    if let Some(f) = env("LIQUID_HIRES_MOMSHARE_LIGHT") {
        p.mom_share_light = f.clamp(0.0, 1.0);
        println!("hires: the missing momentum shared among nodes under {} of a full one", p.mom_share_light);
    }
    // LIQUID_HIRES_SLAVE_GRAD=0 (2026-11-17): a slave's velocity its master's alone (Params::slave_grad)
    if std::env::var("LIQUID_HIRES_SLAVE_GRAD").is_ok_and(|v| v == "0") {
        p.slave_grad = false;
        println!("hires: slaves without their master's gradient");
    }
    // LIQUID_HIRES_SLAVE_FLOCAL=1 (2026-11-17, experiment): a slave keeps the particles' own forces (Params::slave_force_local)
    if std::env::var("LIQUID_HIRES_SLAVE_FLOCAL").is_ok_and(|v| v == "1") {
        p.slave_force_local = true;
        println!("hires: slaves keep the particles' forces");
    }
    // LIQUID_HIRES_SLAVE_GRAD_MODE=n (2026-11-17, diagnostics): Params::slave_grad_zero (2 central terms only, 3 one-sided only)
    if let Some(m) = env("LIQUID_HIRES_SLAVE_GRAD_MODE") {
        p.slave_grad_zero = m.clamp(0.0, 3.0) as u32;
        println!("hires: slave gradient mode {}", p.slave_grad_zero);
    }
    // LIQUID_HIRES_SLAVE_MODE (2026-11-17): the slaves' velocity for the particles (Params::slave_mode)
    if let Some(m) = env("LIQUID_HIRES_SLAVE_MODE") {
        p.slave_mode = m.clamp(0.0, 2.0) as u32;
        println!("hires: slave mode {}", p.slave_mode);
    }
    // LIQUID_HIRES_CSS_GATE=lo,hi (2026-11-18, diagnostics: the splash's "flour"): the surface tension's gate on the local
    // fill (Params::css_gate; 0.25, 0.75; 0,0: none - every particle's colour gradient pulls)
    if let Some((lo, hi)) = std::env::var("LIQUID_HIRES_CSS_GATE").ok().and_then(|v| {
        let mut it = v.split(',').map(|x| x.trim().parse::<f64>());
        Some((it.next()?.ok()?, it.next()?.ok()?))
    }) {
        p.css_gate = (lo, hi);
        println!("hires: the surface tension's gate {lo} - {hi}");
    }
    // LIQUID_HIRES_PRESSURE=n (2026-11-18, A): the pressure as a projection apart from the viscous solve, n CG iterations
    // (Params::pressure / p_iters); its residual printed with the viscous one's
    if let Some(n) = env("LIQUID_HIRES_PRESSURE") {
        p.pressure = true;
        p.p_iters = (n as u32).clamp(1, 62);
        p.p_keep_sound = std::env::var("LIQUID_HIRES_PSOUND").is_ok_and(|v| v == "1");
        // LIQUID_HIRES_NOMAT=1 (2026-11-18, A: which explicit term runs away at the long steps): no material (Newtonian, no gel)
        if std::env::var("LIQUID_HIRES_NOMAT").is_ok_and(|v| v == "1") {
            p.material = None;
        }
        if let Some(d) = env("LIQUID_HIRES_PSTAB") {
            p.p_stab = d.max(0.0);
        }
        if let Some(b) = env("LIQUID_HIRES_PDRIFT") {
            p.p_drift = b.clamp(0.0, 1.0);
        }
        println!("hires: the pressure projection, {} CG iterations, drift taken back {}", p.p_iters, p.p_drift);
    }
    let p_n = if p.pressure { p.p_iters as usize } else { 0 };
    // LIQUID_HIRES_ADHESION=1 (2026-11-18): the wetted solids hold their liquid (Params::adhesion)
    if std::env::var("LIQUID_HIRES_ADHESION").is_ok_and(|v| v == "1") {
        p.adhesion = true;
        println!("hires: the wetted solids hold their liquid");
    }
    // LIQUID_HIRES_POLY_DOF=0 (2026-11-18): the polymer's nodes under B and D as any (Params::poly_dof)
    if std::env::var("LIQUID_HIRES_POLY_DOF").is_ok_and(|v| v == "0") {
        p.poly_dof = false;
        println!("hires: the polymer's nodes under B and D");
    }
    if let Ok(v) = std::env::var("LIQUID_HIRES_FENE") {
        let f: Vec<f64> = v.split(',').filter_map(|x| x.trim().parse::<f64>().ok()).collect();
        if f.len() == 3 {
            p.fene = Some(Fene { lambda: f[0], eta_p: f[1], l2: f[2] });
            println!("hires: FENE-P polymer: lambda {} s, eta_p {} Pa s, L^2 {}", f[0], f[1], f[2]);
        }
    }
    p.gravity = [0.0, -9.81, 0.0];
    // LIQUID_HIRES_NOGRAV=1 (2026-11-18, A: the projection's resting drop spreads to 0.5 mm and sheds a quarter of itself as a
    // skirt of lone particles): no gravity - a drop at rest then has nothing to drive it, whatever it does is the solver's own
    if std::env::var("LIQUID_HIRES_NOGRAV").is_ok_and(|v| v == "1") {
        p.gravity = [0.0, 0.0, 0.0];
        println!("hires: no gravity");
    }
    // LIQUID_HIRES_TILT=deg (2026-11-18, does it hold on a slope as semen does): the floor tilted - gravity turned towards +x
    if let Some(t) = env("LIQUID_HIRES_TILT") {
        let (sn, cs) = t.to_radians().sin_cos();
        p.gravity = [9.81 * sn, -9.81 * cs, 0.0];
        println!("hires: the floor tilted {t} degrees (downhill +x)");
    }
    p.k_bulk = 1000.0 * 12.5 * 12.5;
    p.solids = true;
    p.max_requests = tiles.min(65535) as u32;
    // the spurt's particles at the level's full density (8 a cell) and room to spare
    let volume = std::f64::consts::PI * 0.0028 * 0.0028 * 0.020;
    let per = (0.5 * hs).powi(3);
    // (the game's layout may split them down to level 0)
    let finest = if adaptive { (0.5 * h0).powi(3) } else { per };
    p.max_particles = ((volume / finest) * 1.6) as u32 + 4096;
    // the pool: the most the sort allows (16383 slots), room for the spread spurt's blocks at 0.25 mm
    p.pool_blocks = 16383;
    let mut warp = Warp::new();
    let mut e = Ampm::new(&warp.dev, p).unwrap();
    // the floor: a brick in every tile, its 5^3 points' distance to the floor
    let map_bytes = (tiles * 4).div_ceil(16) * 16;
    let mut bytes = vec![0u8; e.brick_bytes() as usize];
    // the floor's contact cosine: the test's angle (LIQUID_HIRES_THETA; 70 without a contact model: unused then)
    let cos_in = e.p.contact_cos_of(e.p.contact_angle.unwrap_or(70.0)) as f32;
    for t in 0..tiles {
        bytes[t * 4..t * 4 + 4].copy_from_slice(&((t + 1) as u32).to_le_bytes());
        let ty = (t / nt[2] as usize) % nt[1] as usize;
        let base = map_bytes + t * 512 * 4;
        for c in 0..125usize {
            let cy = (c / 5) % 5;
            let y = ((ty * 4 + cy) as f64) * h0;
            let phi = if drip { ceil_y - y } else { y - floor_y };
            bytes[base + c * 16..base + c * 16 + 4].copy_from_slice(&(phi as f32).to_le_bytes());
        }
        bytes[base + 500 * 4..base + 501 * 4].copy_from_slice(&cos_in.to_le_bytes());
    }
    // the bridge: the plates (capped cylinders of BR_R radius, 2 mm thick; the lower one's face at BR_Y0, the upper one's at
    // BR_Y0 + gap), the upper one's speed in its points' velocity
    let (br_r, br_y0, br_h0, br_hf, br_ts) = (0.003f64, 0.006f64, 0.002f64, 0.008f64, 0.05f64);
    let brick_len = e.brick_bytes() as usize;
    let bridge_bricks = move |gap: f64, vtop: f64| -> Vec<u8> {
        let mut b = vec![0u8; brick_len];
        let cyl = |q: [f64; 3], yc: f64| {
            let r = ((q[0] - mid[0]).powi(2) + (q[2] - mid[2]).powi(2)).sqrt() - br_r;
            let y = (q[1] - yc).abs() - 0.001;
            r.max(y).min(0.0) + (r.max(0.0).powi(2) + y.max(0.0).powi(2)).sqrt()
        };
        for t in 0..tiles {
            b[t * 4..t * 4 + 4].copy_from_slice(&((t + 1) as u32).to_le_bytes());
            let tz = t % nt[2] as usize;
            let ty = (t / nt[2] as usize) % nt[1] as usize;
            let tx = t / (nt[2] as usize * nt[1] as usize);
            let base = map_bytes + t * 512 * 4;
            for c in 0..125usize {
                let q = [((tx * 4 + c / 25) as f64) * h0, ((ty * 4 + (c / 5) % 5) as f64) * h0, ((tz * 4 + c % 5) as f64) * h0];
                let lo = cyl(q, br_y0 - 0.001);
                let hi = cyl(q, br_y0 + gap + 0.001);
                let o = base + c * 16;
                b[o..o + 4].copy_from_slice(&(lo.min(hi) as f32).to_le_bytes());
                let vy = if hi < lo { vtop as f32 } else { 0.0 };
                b[o + 8..o + 12].copy_from_slice(&vy.to_le_bytes());
            }
            b[base + 500 * 4..base + 501 * 4].copy_from_slice(&cos_in.to_le_bytes());
        }
        b
    };
    if bridge {
        bytes = bridge_bricks(br_h0, 0.0);
    }
    let staging = crate::common::upload(&warp.dev, &bytes);
    let bricks = crate::common::buffer(&warp.dev, bytes.len() as u64, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COMMON, true);
    unsafe { warp.list.CopyBufferRegion(&bricks, 0, &staging, 0, bytes.len() as u64) };
    warp.run();
    e.set_solid(Some(bricks.clone()));
    // the spurt: particles on a lattice of half a cell inside the column
    let d = {
        let l = (0.85f64 * 0.85 + 0.53 * 0.53).sqrt();
        [0.85 / l, -0.53 / l, 0.0]
    };
    let head = [mid[0], floor_y + 0.006, mid[2]];
    let speed = 1.5f64;
    let s = 0.5 * hs;
    let mut recs = Vec::new();
    let (r0, len) = (0.0028f64, 0.020f64);
    let lo = [head[0] - d[0] * len - r0, head[1] - r0, head[2] - r0];
    let hi = [head[0] + r0, head[1] - d[1] * len + r0, head[2] + r0];
    let n = [((hi[0] - lo[0]) / s).ceil() as i32, ((hi[1] - lo[1]) / s).ceil() as i32, ((hi[2] - lo[2]) / s).ceil() as i32];
    for i in 0..n[0] {
        for j in 0..n[1] {
            for k in 0..n[2] {
                let x = [lo[0] + (f64::from(i) + 0.5) * s, lo[1] + (f64::from(j) + 0.5) * s, lo[2] + (f64::from(k) + 0.5) * s];
                // along the axis from the head back, and off it
                let rel = [x[0] - head[0], x[1] - head[1], x[2] - head[2]];
                let along = -(rel[0] * d[0] + rel[1] * d[1] + rel[2] * d[2]);
                let off = [rel[0] + along * d[0], rel[1] + along * d[1], rel[2] + along * d[2]];
                if along < 0.0 || along > len || off[0] * off[0] + off[1] * off[1] + off[2] * off[2] > r0 * r0 {
                    continue;
                }
                let v = [(speed * d[0]) as f32, (speed * d[1]) as f32, 0.0f32];
                recs.push(e.fresh_record([x[0] as f32, x[1] as f32, x[2] as f32], v, lam0, 0.0, 1));
            }
        }
    }
    // LIQUID_HIRES_CASE=rest (2026-11-14, an analytic check): instead of the spurt, a ball of the same volume
    // laid at rest on the floor (its centre one radius over it, at the landing point). Whatever it does it must not drift: a
    // glob at rest on a level floor has no force along it
    if std::env::var("LIQUID_HIRES_CASE").is_ok_and(|v| v == "rest") {
        recs.clear();
        let r = (3.0 * volume / (4.0 * std::f64::consts::PI)).cbrt();
        let c = [mid[0], floor_y + r, mid[2]];
        let n = (2.0 * r / s).ceil() as i32 + 1;
        for i in 0..n {
            for j in 0..n {
                for k in 0..n {
                    let x = [c[0] - r + (f64::from(i) + 0.5) * s, c[1] - r + (f64::from(j) + 0.5) * s, c[2] - r + (f64::from(k) + 0.5) * s];
                    let q = [x[0] - c[0], x[1] - c[1], x[2] - c[2]];
                    if q[0] * q[0] + q[1] * q[1] + q[2] * q[2] <= r * r {
                        recs.push(e.fresh_record([x[0] as f32, x[1] as f32, x[2] as f32], [0.0; 3], lam0, 0.0, 1));
                    }
                }
            }
        }
        println!("hires: at rest: a ball of {:.2} mm radius on the floor", r * 1e3);
    }
    if drip {
        recs.clear();
        let r = (3.0 * volume / (4.0 * std::f64::consts::PI)).cbrt();
        // touching the ceiling: its top a lattice spacing into the wall's band
        let c = [mid[0], ceil_y - r + 0.5 * s, mid[2]];
        let n = (2.0 * r / s).ceil() as i32 + 1;
        for i in 0..n {
            for j in 0..n {
                for k in 0..n {
                    let x = [c[0] - r + (f64::from(i) + 0.5) * s, c[1] - r + (f64::from(j) + 0.5) * s, c[2] - r + (f64::from(k) + 0.5) * s];
                    let q = [x[0] - c[0], x[1] - c[1], x[2] - c[2]];
                    if q[0] * q[0] + q[1] * q[1] + q[2] * q[2] <= r * r && x[1] < ceil_y {
                        recs.push(e.fresh_record([x[0] as f32, x[1] as f32, x[2] as f32], [0.0; 3], lam0, 0.0, 1));
                    }
                }
            }
        }
        println!("hires: drip: a ball of {:.2} mm radius hanging under the ceiling", r * 1e3);
    }
    if bridge {
        recs.clear();
        let n = [(2.0 * br_r / s).ceil() as i32, (br_h0 / s).round() as i32, (2.0 * br_r / s).ceil() as i32];
        for i in 0..n[0] {
            for j in 0..n[1] {
                for k in 0..n[2] {
                    let x = [mid[0] - br_r + (f64::from(i) + 0.5) * s, br_y0 + (f64::from(j) + 0.5) * s, mid[2] - br_r + (f64::from(k) + 0.5) * s];
                    if (x[0] - mid[0]).powi(2) + (x[2] - mid[2]).powi(2) <= br_r * br_r {
                        recs.push(e.fresh_record([x[0] as f32, x[1] as f32, x[2] as f32], [0.0; 3], lam0, 0.0, 1));
                    }
                }
            }
        }
        println!(
            "hires: bridge: {:.1} uL between plates of {:.1} mm radius {:.1} mm apart, drawn to {:.1} mm in {:.0} ms",
            std::f64::consts::PI * br_r * br_r * br_h0 * 1e9,
            br_r * 1e3,
            br_h0 * 1e3,
            br_hf * 1e3,
            br_ts * 1e3
        );
    }
    println!("hires: {} particles, {:.3} mL", recs.len(), recs.len() as f64 * per * 1e6);
    let lev = vec![lam0; tiles];
    e.record_set_layout(&warp.list, &lev, None);
    e.record_load(&warp.list, &recs, 0);
    warp.run();
    e.reset_uploads();
    // the game's controller (ampm_rt.rs, the engine's making: the pour's, the work budget for the real-time target, no
    // pins - the spurt is laid, no jet) and its first plan before the first step
    let mut ctl = adaptive.then(|| {
        // (2026-11-18, A) the engine's own sound (0 with the projection unless LIQUID_HIRES_PSOUND=1)
        let c = e.p.sound();
        let mut wm = WorkModel::pour(THROUGHPUT, REALTIME, c, 30.0, LEVELS);
        wm.budget = THROUGHPUT / REALTIME;
        wm.w_sub = 0.35e-3 * THROUGHPUT;
        // LIQUID_HIRES_BUDGET (particle steps a simulated second): the work budget instead of the game's (1e12: the levels by
        // importance alone - what the layout does when the substeps are free)
        if let Some(b) = env("LIQUID_HIRES_BUDGET") {
            wm.budget = b;
        }
        let mut ctrl = Controller::pour(H0, LEVELS, nt.map(|n| n as usize), None, wm);
        ctrl.spec.budget = BUDGET;
        ctrl
    });
    let mut clock = RelayoutClock::default();
    // how far ahead the wall films count liquid on its way to a solid: the clock's fewest frames between plans (they land at
    // once here); LIQUID_HIRES_LOOK=0: only what lies within a cell of one
    let look = if std::env::var("LIQUID_HIRES_LOOK").is_ok_and(|v| v == "0") { 0.0 } else { f64::from(clock.every_min) / 60.0 } as f32;
    let mut lay = (lev.clone(), None, 0u32);
    if let Some(ctrl) = ctl.as_mut() {
        let line = relayout(&mut e, &mut warp, ctrl, &mut lay, env("LIQUID_HIRES_BUDGET").unwrap_or(clock.physics_budget(THROUGHPUT, REALTIME)), look);
        clock.done(0.0);
        println!("hires: 0.000 s: {line}");
    }
    let c = (12.5f64 * 12.5).sqrt();
    let mut t = 0.0f64;
    let mut vmax = speed;
    // the fastest particle alone (vmax: the step rule's speed, the polymer's wave too)
    let mut vpart = speed;
    let frame = 1.0 / 60.0;
    // LIQUID_HIRES_DT_SCALE=k (2026-11-19: which loses more, a step past the rule's or a coarser grid): the step
    // the rule gives times k (a frame at most); the substeps taken are printed at the end
    let dt_scale = env("LIQUID_HIRES_DT_SCALE").unwrap_or(1.0).max(0.01);
    // The rule's limits apart (2026-11-19, the same question with every part of the physics on: the polymer's explicit
    // stress has a limit of its own that a blanket scale breaks). With any of these the step is the least of:
    // LIQUID_HIRES_AC=k times the acoustic one (4 h / c: the implicit bulk's - an accuracy limit of its solve, to be bought
    // with iterations); LIQUID_HIRES_CFL=a (0.32) cells a step at the fastest particle's speed, never taken under
    // LIQUID_HIRES_VFLOOR (0.24 m/s); 0.32 cells a step of the polymer's tangent wave; the explicit surface tension's
    // capillary limit; a frame
    let (ac, cfl, vfloor) = (env("LIQUID_HIRES_AC"), env("LIQUID_HIRES_CFL"), env("LIQUID_HIRES_VFLOOR"));
    let apart = ac.is_some() || cfl.is_some() || vfloor.is_some();
    let mut wave_poly = 0.0f64;
    let mut total_sub = 0u64;
    let started = std::time::Instant::now();
    let mut last: Vec<[f32; RECORD_FLOATS]> = Vec::new();
    while t < seconds - 1e-9 {
        if bridge && t < br_ts + 2.0 * frame {
            let moving = t < br_ts;
            let gap = br_h0 + (br_hf - br_h0) * (t / br_ts).min(1.0);
            let vtop = if moving { (br_hf - br_h0) / br_ts } else { 0.0 };
            let up = crate::common::upload(&warp.dev, &bridge_bricks(gap, vtop));
            unsafe { warp.list.CopyBufferRegion(&bricks, 0, &up, 0, e.brick_bytes()) };
            warp.run();
            // the plates' speed is in the step rule too (a wall the liquid must not outrun)
            vmax = vmax.max(vtop);
        }
        // the step rule at the layout's finest level (the game's: h_min = h0 2^min_level)
        let h_min = h0 * f64::from(1u32 << e.min_level.clamp(0, 16));
        let capillary = if c > 0.0 || e.p.gamma <= 0.0 { f64::INFINITY } else { (e.p.rho * h_min.powi(3) / (2.0 * std::f64::consts::PI * e.p.gamma * e.p.st_calib)).sqrt() };
        let dt = (0.4 * h_min / (1.25 * vmax).max(0.3)).min(if c > 0.0 { 4.0 * h_min / c } else { f64::INFINITY }).min(capillary).min(frame);
        let dt = if apart {
            let cap = if e.p.gamma > 0.0 { (e.p.rho * h_min.powi(3) / (2.0 * std::f64::consts::PI * e.p.gamma * e.p.st_calib)).sqrt() } else { f64::INFINITY };
            (ac.unwrap_or(1.0) * 4.0 * h_min / c)
                .min(cfl.unwrap_or(0.32) * h_min / vpart.max(vfloor.unwrap_or(0.24)))
                .min(if wave_poly > 0.0 { 0.32 * h_min / wave_poly } else { f64::INFINITY })
                .min(cap)
                .min(frame)
        } else {
            (dt * dt_scale).min(frame)
        };
        let n_sub = (frame / dt).ceil() as u32;
        total_sub += u64::from(n_sub);
        // (2026-11-17) a blown-up velocity stops the run here instead of asking for millions of substeps (the lambda 1 s
        // sweep: 21 GB of the card before it was stopped): a particle at 50 m/s, or more than 20000 substeps a frame (the
        // polymer's stiff wave at lambda 1 s asks some 3000 at 0.5 mm: run, in command lists of at most 2048)
        assert!(
            vmax.is_finite() && vpart < 50.0 && n_sub <= 20000,
            "ampm hires: blew up at {t:.3} s: fastest particle {vpart:.3e} m/s, the step rule's speed {vmax:.3e} m/s, {n_sub} substeps a frame"
        );
        let dt = frame / f64::from(n_sub);
        // (2026-11-18, the walls' adhesion) while the upper plate moves its bricks are made again 20 times a frame: made once
        // a frame the plate jumped 2 mm (8 cells at 0.25 mm) at each, and no wall band could stay with its liquid
        let pieces: u32 = if bridge && t < br_ts + 2.0 * frame { 20.min(n_sub) } else { 1 };
        let mut done = 0u32;
        for j in 0..pieces {
            if j > 0 {
                warp.run();
                e.reset_uploads();
                let tj = t + frame * f64::from(j) / f64::from(pieces);
                let gap = br_h0 + (br_hf - br_h0) * (tj / br_ts).min(1.0);
                let vtop = if tj < br_ts { (br_hf - br_h0) / br_ts } else { 0.0 };
                let up = crate::common::upload(&warp.dev, &bridge_bricks(gap, vtop));
                unsafe { warp.list.CopyBufferRegion(&bricks, 0, &up, 0, e.brick_bytes()) };
                warp.run();
            }
            let upto = n_sub * (j + 1) / pieces;
            let mut left = upto - done;
            done = upto;
        while left > 0 {
            let b = left.min(2048);
            for _ in 0..b {
                e.record_step(&warp.list, dt as f32);
            }
            left -= b;
            if left > 0 {
                warp.run();
                e.reset_uploads();
            }
        }
        }
        // (2026-11-14, what a substep's 16 CG iterations buy) every 0.1 s, the frame's last substep: the preconditioned
        // residual after each iteration against the first, sqrt(r.z / r0.z) (the scalars' S_RZ slots 0 - 16; read before
        // the max-speed pass, whose prep clears them)
        if ((t / frame).round() as u32) % 6 == 0 {
            e.record_counters(&warp.list);
            warp.run();
            e.reset_uploads();
            let (_, sc) = e.read_counters();
            if sc.len() > cg_n && sc[0] > 0.0 {
                // LIQUID_HIRES_CG_ALL=1 (2026-11-18, the solver's cost: how many of the iterations each substep needs): every one
                let at: Vec<usize> = if std::env::var("LIQUID_HIRES_CG_ALL").is_ok_and(|v| v == "1") {
                    (1..=cg_n).collect()
                } else {
                    [8usize, 16, 32, 48, 62].into_iter().filter(|&i| i < cg_n).chain(std::iter::once(cg_n)).collect()
                };
                let rel: Vec<String> = at.iter().map(|&i| format!("{i}: {:.0e}", (f64::from(sc[i].max(0.0)) / f64::from(sc[0])).sqrt())).collect();
                println!("hires: {t:.3} s: CG residual after iterations {}", rel.join(", "));
                let ps = kks_liquid::ampm::S_PRZ;
                if p_n > 0 && sc.len() > ps + p_n && sc[ps] > 0.0 {
                    let rel: Vec<String> = (1..=p_n).filter(|i| p_n <= 16 || i % 4 == 0 || *i == p_n).map(|i| format!("{i}: {:.0e}", (f64::from(sc[ps + i].max(0.0)) / f64::from(sc[ps])).sqrt())).collect();
                    println!("hires: {t:.3} s: pressure CG residual after iterations {}", rel.join(", "));
                }
            }
        }
        e.record_max_speed(&warp.list);
        e.record_export(&warp.list);
        e.record_counters(&warp.list);
        warp.run();
        e.reset_uploads();
        last = e.read_export();
        assert_eq!(e.steps_refused(), 0, "ampm hires: substeps refused (more than MAX_LIST_STEPS in one command list)");
        // (2026-11-17) the polymer's state every 0.05 s: the most stretched particle's tr c / L^2 and f, its stress scale
        // eta_p / lambda f tr c (Pa)
        if let (Some(fp), true) = (e.p.fene, ((t / frame).round() as u32) % 3 == 0) {
            let (mut tr_max, mut f_max) = (0.0f64, 0.0f64);
            for r in last.iter().filter(|r| r[63].to_bits() == 1) {
                let tr = f64::from(r[64]) + f64::from(r[65]) + f64::from(r[66]);
                tr_max = tr_max.max(tr);
                f_max = f_max.max(1.0 / (1.0 - tr / fp.l2).max(1e-6));
            }
            println!(
                "hires: {t:.3} s: polymer: tr c / L^2 at most {:.4}, f at most {:.3e}, stress scale {:.3e} Pa; the step rule's speed {:.3} m/s, {n_sub} substeps of {:.1} us",
                tr_max / fp.l2,
                f_max,
                fp.eta_p / fp.lambda * f_max * tr_max,
                vmax,
                dt * 1e6
            );
        }
        // (2026-11-14) does it slide or roll: every 0.05 s the volume-weighted centroid along x, its mean velocity along x,
        // and the mean velocity along x of the liquid within 1 mm of the floor (the contact layer; a sticky wall holds it)
        if bridge && ((t / frame).round() as u32) % 2 == 0 {
            // the slices of h0 between the plates' faces (half a slice clear of each): the narrowest one's equivalent radius
            let gap = br_h0 + (br_hf - br_h0) * (t / br_ts).min(1.0);
            let (y_lo, y_hi) = (br_y0 + 0.5 * h0, br_y0 + gap - 0.5 * h0);
            let ns = ((y_hi - y_lo) / h0).floor().max(1.0) as usize;
            let mut area = vec![0.0f64; ns];
            for r in last.iter().filter(|r| r[63].to_bits() == 1) {
                let y = f64::from(r[1]);
                if y >= y_lo && y < y_lo + ns as f64 * h0 {
                    area[((y - y_lo) / h0) as usize] += f64::from(r[16]) * (1.0 + f64::from(r[15])) / h0;
                }
            }
            let (imin, amin) = area.iter().enumerate().fold((0, f64::MAX), |m, (i, &a)| if a < m.1 { (i, a) } else { m });
            // (2026-11-18, the walls' adhesion) the volume within 1 mm under the upper plate's face and its mean upward
            // velocity - does the liquid go with the plate
            let (mut v_up, mut vy_up) = (0.0f64, 0.0f64);
            for r in last.iter().filter(|r| r[63].to_bits() == 1) {
                let y = f64::from(r[1]);
                if y > br_y0 + gap - 1e-3 && y < br_y0 + gap {
                    let vol = f64::from(r[16]) * (1.0 + f64::from(r[15]));
                    v_up += vol;
                    vy_up += vol * f64::from(r[4]);
                }
            }
            println!(
                "hires: {t:.3} s: bridge: gap {:.2} mm, the narrowest slice {:.3} mm in radius at {:.2} mm over the lower plate{}; \
                 {:.2} uL within 1 mm under the upper plate, rising at {:.3} m/s",
                gap * 1e3,
                (amin / std::f64::consts::PI).sqrt() * 1e3,
                (y_lo + (imin as f64 + 0.5) * h0 - br_y0) * 1e3,
                if amin <= 0.0 { " - parted" } else { "" },
                v_up * 1e9,
                if v_up > 0.0 { vy_up / v_up } else { 0.0 }
            );
        }
        if drip && ((t / frame).round() as u32) % 3 == 0 {
            // the depths under the ceiling in layers of h0: the lowest liquid, and the first empty layer with liquid under
            // it (parted there)
            let nl = (span[1] / h0).ceil() as usize + 1;
            let mut occ = vec![0u32; nl];
            let mut deepest = 0.0f64;
            for r in last.iter().filter(|r| r[63].to_bits() == 1) {
                let dpt = (ceil_y - f64::from(r[1])).max(0.0);
                deepest = deepest.max(dpt);
                occ[((dpt / h0) as usize).min(nl - 1)] += 1;
            }
            let low = (deepest / h0) as usize;
            let gap = (0..low.min(nl)).find(|&i| occ[i] == 0).map(|i| i as f64 * h0);
            println!(
                "hires: {t:.3} s: drip: the liquid down to {:.1} mm under the ceiling{}",
                deepest * 1e3,
                gap.map_or(" (one piece along it)".to_string(), |g| format!(", parted at {:.1} mm", g * 1e3))
            );
        }
        if !drip && !bridge && ((t / frame).round() as u32) % 3 == 0 {
            let (mut w, mut cx, mut vx, mut wb, mut vb) = (0.0f64, 0.0f64, 0.0f64, 0.0f64, 0.0f64);
            for r in last.iter().filter(|r| r[63].to_bits() == 1) {
                let vol = f64::from(r[16]) * (1.0 + f64::from(r[15]));
                w += vol;
                cx += vol * (f64::from(r[0]) - mid[0]);
                vx += vol * f64::from(r[3]);
                if f64::from(r[1]) - floor_y < 0.001 {
                    wb += vol;
                    vb += vol * f64::from(r[3]);
                }
            }
            if w > 0.0 {
                println!(
                    "hires: {t:.3} s: centroid x {:.2} mm, mean vx {:.3} m/s; within 1 mm of the floor {:.0} % of it, its vx {:.3} m/s",
                    cx / w * 1e3,
                    vx / w,
                    wb / w * 100.0,
                    if wb > 0.0 { vb / wb } else { 0.0 }
                );
            }
        }
        let (cn, _) = e.read_counters();
        // (2026-11-17) the polymer's tangent wave too: the step rule must not let its explicit stress outrun a cell
        let wave = f64::from(Ampm::polymer_wave_from(&cn));
        vpart = f64::from(Ampm::vmax_from(&cn));
        wave_poly = wave;
        vmax = vpart.max(wave).max(0.05);
        t += frame;
        // the game's worker asks the clock every chunk (a chunk a frame here); none after the last frame (its export is
        // what is written)
        if let Some(ctrl) = ctl.as_mut() {
            if clock.due(vmax, frame, 4.0 * h_min, false) && t < seconds - 1e-9 {
                let line = relayout(&mut e, &mut warp, ctrl, &mut lay, env("LIQUID_HIRES_BUDGET").unwrap_or(clock.physics_budget(THROUGHPUT, REALTIME)), look);
                clock.done(0.0);
                println!("hires: {t:.3} s: {line}");
            }
        }
    }
    let alive: Vec<&[f32; RECORD_FLOATS]> = last.iter().filter(|r| r[63].to_bits() == 1).collect();
    let lowest = alive.iter().fold(f32::MAX, |m, r| m.min(r[1]));
    let (mut x0, mut x1, mut z0, mut z1) = (f32::MAX, f32::MIN, f32::MAX, f32::MIN);
    for r in &alive {
        x0 = x0.min(r[0]);
        x1 = x1.max(r[0]);
        z0 = z0.min(r[2]);
        z1 = z1.max(r[2]);
    }
    println!(
        "hires: after {seconds} s ({:.0} s, {total_sub} substeps): {} particles, spread x {:.1} .. {:.1} mm, z {:.1} .. {:.1} mm, lowest {:.2} mm over the floor",
        started.elapsed().as_secs_f64(),
        alive.len(),
        (f64::from(x0) - mid[0]) * 1e3,
        (f64::from(x1) - mid[0]) * 1e3,
        (f64::from(z0) - mid[2]) * 1e3,
        (f64::from(z1) - mid[2]) * 1e3,
        (f64::from(lowest) - floor_y) * 1e3
    );
    let (nfrag, outside, small) = fragments(&alive, 1.5 * s);
    println!(
        "hires: fragments: {nfrag} (neighbours within {:.2} mm), {:.1} % of the volume outside the largest, {small} of fewer than 10 particles",
        1.5 * s * 1e3,
        outside * 100.0
    );
    let out = std::env::var("LIQUID_HIRES_OUT").unwrap_or_else(|_| format!("hires_{:.0}um_l{level}.csv", h0 * 1e6));
    let mut f = std::io::BufWriter::new(std::fs::File::create(&out).expect("the output"));
    writeln!(f, "x,y,z,volume,level").unwrap();
    for r in &alive {
        let vol = f64::from(r[16]) * (1.0 + f64::from(r[15]));
        writeln!(
            f,
            "{:.7},{:.7},{:.7},{:.6e},{}",
            f64::from(r[0]) - mid[0],
            f64::from(r[1]) - floor_y,
            f64::from(r[2]) - mid[2],
            vol,
            r[30].to_bits() as i32
        )
        .unwrap();
    }
    println!("hires: written {out}");
    let (cn, _) = e.read_counters();
    println!("hires: block pool overflow {} (0: none lost)", cn[2]);
    println!("hires: slaves {} node-steps (isolated hung on a root {}, left their own {}) since the last rebuild", cn[100], cn[101], cn[102]);
    warp.check("ampm hires");
}

/// The particles joined by neighbours within `link` (a hash grid of that cell, union-find over the 27 cells round each):
/// the pieces, the volume fraction outside the largest, the pieces of fewer than 10 particles
fn fragments(alive: &[&[f32; RECORD_FLOATS]], link: f64) -> (usize, f64, usize) {
    use std::collections::HashMap;
    let n = alive.len();
    if n == 0 {
        return (0, 0.0, 0);
    }
    let key = |r: &[f32; RECORD_FLOATS]| ((f64::from(r[0]) / link).floor() as i64, (f64::from(r[1]) / link).floor() as i64, (f64::from(r[2]) / link).floor() as i64);
    let mut grid: HashMap<(i64, i64, i64), Vec<usize>> = HashMap::new();
    for (i, r) in alive.iter().enumerate() {
        grid.entry(key(r)).or_default().push(i);
    }
    let mut parent: Vec<usize> = (0..n).collect();
    fn find(p: &mut [usize], mut i: usize) -> usize {
        while p[i] != i {
            p[i] = p[p[i]];
            i = p[i];
        }
        i
    }
    let l2 = link * link;
    for (i, r) in alive.iter().enumerate() {
        let (a, b, c) = key(r);
        for da in -1..=1 {
            for db in -1..=1 {
                for dc in -1..=1 {
                    if let Some(js) = grid.get(&(a + da, b + db, c + dc)) {
                        for &j in js {
                            if j <= i {
                                continue;
                            }
                            let q = alive[j];
                            let d = [f64::from(r[0] - q[0]), f64::from(r[1] - q[1]), f64::from(r[2] - q[2])];
                            if d[0] * d[0] + d[1] * d[1] + d[2] * d[2] <= l2 {
                                let (x, y) = (find(&mut parent, i), find(&mut parent, j));
                                if x != y {
                                    parent[x] = y;
                                }
                            }
                        }
                    }
                }
            }
        }
    }
    let mut vol: HashMap<usize, (f64, usize)> = HashMap::new();
    let mut total = 0.0;
    for (i, r) in alive.iter().enumerate() {
        let v = f64::from(r[16]) * (1.0 + f64::from(r[15]));
        total += v;
        let root = find(&mut parent, i);
        let e = vol.entry(root).or_insert((0.0, 0));
        e.0 += v;
        e.1 += 1;
    }
    let largest = vol.values().fold(0.0f64, |m, v| m.max(v.0));
    let small = vol.values().filter(|v| v.1 < 10).count();
    (vol.len(), if total > 0.0 { 1.0 - largest / total } else { 0.0 }, small)
}

/// One relayout as the game's worker does it (ampm_rt.rs): the tile statistics with the wall films, the controller under the
/// work budget, the particles resampled when the layout changed, at every CONSOLIDATE_EVERY-th (the full resample) or when
/// some are misplaced; recorded and run. `lay`: the layout, its keep_fine mask and the relayouts so far. Returns a line for
/// the log: the liquid's tiles by level and those at a wall among them
fn relayout(e: &mut Ampm, warp: &mut Warp, ctrl: &mut Controller, lay: &mut (Vec<i32>, Option<Vec<bool>>, u32), budget: f64, look: f32) -> String {
    e.record_tile_stats(&warp.list, look);
    warp.run();
    e.reset_uploads();
    let (v, vm, ntile, misplaced) = e.read_tile_stats();
    let walls = e.read_tile_walls();
    let reach = e.read_tile_reach();
    let n_particles = ntile.iter().map(|&k| k as usize).sum::<usize>();
    ctrl.set_walls(Some(&walls));
    // LIQUID_HIRES_REACH=0: without the tiles the liquid reaches (the buffer ahead of what moves)
    if std::env::var("LIQUID_HIRES_REACH").is_ok_and(|v| v == "0") {
        ctrl.set_reach(None);
    } else {
        ctrl.set_reach(Some(&reach));
    }
    if let Some(w) = ctrl.work.as_mut() {
        w.budget = budget;
    }
    let (lev, info) = ctrl.update_stats(&v, &vm, n_particles, Some(&lay.0), Some(&ntile));
    lay.2 += 1;
    let changed = lev != lay.0;
    let full = lay.2 % CONSOLIDATE_EVERY == 0;
    let nt = e.p.ntiles;
    let mut reload = None;
    let mut moved = 0;
    if changed || full || misplaced > 0 {
        e.record_export(&warp.list);
        warp.run();
        e.reset_uploads();
        let p = to_ctl(&e.read_export());
        let n0 = p.x.len();
        let tl = TileLayout::new(H0, LEVELS, nt.map(|n| n as usize), &lev, info.keep_fine.as_deref());
        let (p2, st) = if full { resample(p, &tl, ResampleParams::default()) } else { resample_local(p, &tl, 2, 0.5) };
        moved = st.n_split + st.n_merge + st.n_consolidate + st.n_tiny;
        if moved > 0 || p2.x.len() != n0 || n0 != e.n_host as usize {
            reload = Some(from_ctl(&p2));
        }
    }
    if changed || info.keep_fine != lay.1 {
        let flat = flat_tiles(&lev, nt, LEVELS);
        e.record_set_layout_keep(&warp.list, &lev, Some(&flat), info.keep_fine.as_deref());
        lay.0 = lev;
        lay.1 = info.keep_fine;
    }
    if let Some(r) = reload.as_ref() {
        e.record_load(&warp.list, r, 0);
    }
    warp.run();
    e.reset_uploads();
    let reached = reach.iter().enumerate().filter(|&(i, &r)| r > 0.0 && ntile[i] == 0.0).count();
    let (mut by, mut at_wall) = ([0usize; 4], [0usize; 4]);
    for (i, &l) in lay.0.iter().enumerate() {
        if ntile[i] > 0.0 {
            let k = l.clamp(0, 3) as usize;
            by[k] += 1;
            if walls[i] > 0.0 {
                at_wall[k] += 1;
            }
        }
    }
    format!(
        "relayout {}: {n_particles} particles, {misplaced} misplaced, {moved} resampled{}; the liquid's tiles by level {by:?}, at a wall {at_wall:?}; {reached} empty tiles it reaches",
        lay.2,
        if reload.is_some() { " (reloaded)" } else { "" }
    )
}
