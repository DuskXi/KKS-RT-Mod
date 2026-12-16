//! LIQUID_ONLY=drop (design sections 63, 64): a weightless drop rings at Rayleigh's frequency and damps at Lamb's rate.
//! Gravity off (settings[23] = 0), a nozzle 2 cm across lets out a slug 1.6 cm long at 1 m/s (about 5 mL): every particle
//! moving alike, a short cylinder at rest in its own frame. It pulls itself round and rings in its l = 2 mode; its shape,
//! the second moment along the slug's axis less across it over R^2, at 240 frames a second for 1.2 s. What physics says
//! (Rayleigh 1879; Lamb 1932): w0^2 = 8 gamma / (rho R^3), an amplitude that falls as e^(-beta t), beta = 5 nu / R^2 (beta
//! past w0: no ringing, it creeps round). Above all it ends round: what deformation is left at the end is the liquid
//! holding a shape it should not (the pair cohesion froze it, SPlisHSPlasH's 43 - 82 % of its start, section 63).
//! Printed per liquid and spacing: the ringing (rad/s; from the swings past the noise, after the slug's own deformation has
//! relaxed), its decay (1/s; from those swings), the deformation left. Asserted: the drop stays whole (under 2 % of it
//! off). With the continuum surface force (section 64) every drop rings within 9 - 18 % of Rayleigh (closer the finer the
//! spacing), ends round and stays whole. The slug leaves at 1 m/s: at 0.3 m/s its back is still being fed while its surface
//! tension rounds it, its middle bulges back into the nozzle and the next particles come out inside it (4 - 6 % thrown off
//! there: the nozzle's own problem, not the drop's).
//! LIQUID_DROP=water15,viscous15,honey15,water10,viscous10,honey10 picks cases; LIQUID_DROP_SPEED the slug's speed,
//! LIQUID_DROP_GAMMA another surface tension, LIQUID_DROP_RATE / LIQUID_DROP_ITERATIONS the substeps a second and the
//! density solve's passes; LIQUID_DROP_TRACE prints the shape each frame, LIQUID_DROP_FRAMES=file every 12th frame's
//! particles after the slug left, LIQUID_DROP_EARLY=file every other frame's from the first (for a look).

use crate::common::*;
use crate::view::*;
use kks_liquid::*;

const FLOOR: i32 = 88;

struct Case {
    name: &'static str,
    rho: f32,
    mu: f32,
    gamma: f32,
    spacing: f32, // mm
}

pub fn a_weightless_drop_rings() {
    let cases = [
        Case { name: "water15", rho: 998.0, mu: 0.001, gamma: 0.0728, spacing: 1.5 },
        Case { name: "viscous15", rho: 1012.0, mu: 0.05, gamma: 0.06, spacing: 1.5 },
        Case { name: "honey15", rho: 1012.0, mu: 0.5, gamma: 0.06, spacing: 1.5 },
        Case { name: "water10", rho: 998.0, mu: 0.001, gamma: 0.0728, spacing: 1.0 },
        Case { name: "viscous10", rho: 1012.0, mu: 0.05, gamma: 0.06, spacing: 1.0 },
        Case { name: "honey10", rho: 1012.0, mu: 0.5, gamma: 0.06, spacing: 1.0 },
    ];
    let only = std::env::var("LIQUID_DROP").unwrap_or_default();
    std::env::set_var("LIQUID_FPS", "240");
    let mut broken = Vec::new();
    for c in &cases {
        if !only.is_empty() && !only.split(',').any(|s| s.trim() == c.name) {
            continue;
        }
        let r = unsafe { one(c) };
        let nu = f64::from(c.mu / c.rho);
        let w0 = (8.0 * f64::from(c.gamma) / (f64::from(c.rho) * r.radius.powi(3))).sqrt();
        let beta = 5.0 * nu / (r.radius * r.radius);
        println!(
            "drop, {} (mu {} Pa s, gamma {} N/m, {} mm): R {:.2} cm, {} particles ({} - {} in the drop); rings at {:.1} rad/s (Rayleigh {w0:.1}{}), decays at {:.2} 1/s (Lamb {beta:.2}), {:.0} % of its start deformation left at the end (shape {:+.3} -> {:+.3})",
            c.name,
            c.mu,
            c.gamma,
            c.spacing,
            r.radius * 100.0,
            r.most,
            r.fewest,
            r.most,
            r.omega,
            if beta > w0 { "; overdamped: none" } else { "" },
            r.decay,
            r.left * 100.0,
            r.start,
            r.end
        );
        if r.fewest * 50 < r.most * 49 {
            broken.push(c.name);
        }
    }
    std::env::remove_var("LIQUID_FPS");
    assert!(broken.is_empty(), "drops that came apart: {broken:?}");
}

struct Ring {
    radius: f64,
    omega: f64,
    decay: f64,
    left: f64,
    start: f64,
    end: f64,
    fewest: usize,
    most: usize,
}

unsafe fn one(c: &Case) -> Ring {
    let mut warp = Warp::new();
    let heap = BridgeHeap::new(&warp.dev);
    let f = 4.0f32;
    let floor = Mesh::new(&warp, &heap, 0, vec![-f, 0.0, -f, f, 0.0, -f, f, 0.0, f, -f, 0.0, f], [0.0, 1.0, 0.0], vec![0, 2, 1, 0, 3, 2], vec![0.0, 0.0, 1.0, 0.0, 1.0, 1.0, 0.0, 1.0]);
    let (blas, _scratch) = warp.blas(floor.gpu_positions.GetGPUVirtualAddress(), 4, 12, Some((floor.gpu_indices.GetGPUVirtualAddress(), 6)));
    let (tlas, _tscratch, _instances) = warp.tlas(&blas, 0, 0x04);
    warp.run();
    let (tlas, records) = (tlas.GetGPUVirtualAddress(), floor.record.GetGPUVirtualAddress());
    let owners = [floor.owner(FLOOR, 0)];
    std::env::set_var("LIQUID_DUMP", "1");
    assert_eq!(lq_create(&heap.create_info(&warp)), LQ_OK);
    let mut settings = [0.0f32; 24];
    settings[..18].copy_from_slice(&[1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 30.0, 200.0, -50.0, 0.05, 0.8, 1.0, 0.0, 1.0, 1.0]);
    settings[18] = 1.0;
    settings[19] = c.spacing;
    settings[20] = 262144.0;
    settings[22] = 1.0;
    settings[23] = 0.0; // weightless
    // LIQUID_DROP_RATE: the substeps a second (480; a look at the time step's part in the surface force's stability)
    if let Some(rate) = std::env::var("LIQUID_DROP_RATE").ok().and_then(|v| v.parse::<f32>().ok()) {
        settings[3] = rate;
    }
    // LIQUID_DROP_ITERATIONS: the density solve's passes a substep (3)
    if let Some(n) = std::env::var("LIQUID_DROP_ITERATIONS").ok().and_then(|v| v.parse::<f32>().ok()) {
        settings[5] = n;
    }
    assert_eq!(lq_settings(settings.as_ptr(), 24), LQ_OK);
    // LIQUID_DROP_GAMMA: another surface tension (N/m; a look at what comes from it)
    let gamma = std::env::var("LIQUID_DROP_GAMMA").ok().and_then(|v| v.parse::<f32>().ok()).unwrap_or(c.gamma);
    let liquid: [f32; 18] = [c.rho, c.mu, c.mu, 0.0, 1.0, gamma, 0.0, 0.0, 0.0, 0.0, 0.3, 0.6, 1.0, 0.0, 0.0, c.spacing, 0.0, 0.0];
    assert_eq!(lq_set_type(1, liquid.as_ptr(), 18), LQ_OK);
    let cam = Camera::new([0.2, 1.0, -0.6], [0.2, 1.0, 0.0], [0.0, 1.0, 0.0], 256, 256);
    let fps = test_fps().round() as i32;
    let started = 2;
    // LIQUID_DROP_SPEED: the slug's speed (m/s; 1)
    let speed = std::env::var("LIQUID_DROP_SPEED").ok().and_then(|v| v.parse::<f32>().ok()).unwrap_or(1.0);
    let length = 0.016f32;
    let mut shape: Vec<(f64, f64)> = Vec::new();
    let mut ring = Ring { radius: 0.0, omega: 0.0, decay: 0.0, left: 0.0, start: 0.0, end: 0.0, fewest: usize::MAX, most: 0 };
    for frame in 0..(1.3 * f64::from(fps)) as i32 {
        let mut e = [0.0f32; 16];
        e[0] = 16.0;
        e[1] = 1.0;
        e[2..5].copy_from_slice(&[0.0, 1.0, 0.0]);
        e[5..8].copy_from_slice(&[1.0, 0.0, 0.0]);
        e[8] = std::f32::consts::PI * 0.01 * 0.01 * speed * 1000.0; // L/s through a nozzle 2 cm across
        e[9] = speed;
        e[14] = c.spacing;
        e[15] = length / speed;
        let emit: &[f32] = if frame >= started { &e } else { &[] };
        frame_boxes(&mut warp, &heap, &owners, records, tlas, frame, emit, &[], &cam);
        let t = f64::from(frame - started) / f64::from(fps);
        // LIQUID_DROP_EARLY=file: every other frame's particles from the first (time, position, velocity, mass, state)
        if let (Ok(path), true) = (std::env::var("LIQUID_DROP_EARLY"), frame >= started && t < 0.15 && (frame - started) % 2 == 0) {
            use std::io::Write;
            let mut f = std::fs::OpenOptions::new().create(true).append(true).open(&path).unwrap();
            for q in [0, 1].iter().flat_map(|&l| dump(l)) {
                writeln!(f, "{t:.4},{},{},{},{},{},{},{},{},{},{},{}", q[0], q[1], q[2], q[10], q[11], q[12], q[4], q[3], q[7], q[8], q[9]).unwrap();
            }
        }
        if t < f64::from(length / speed) + 0.03 {
            continue; // the slug still leaving the nozzle
        }
        let all: Vec<_> = [0, 1].iter().flat_map(|&l| dump(l)).collect();
        let n = all.len() as f64;
        if n < 50.0 {
            break;
        }
        // the drop: the particles within 3 cm of its centre, the centre found from the mean of all by taking the mean of those
        // near it a few times (what flew off pulls the mean of all away from the drop)
        let mut cen = all.iter().fold([0.0f64; 3], |a, q| [a[0] + f64::from(q[0]) / n, a[1] + f64::from(q[1]) / n, a[2] + f64::from(q[2]) / n]);
        let within = |c: [f64; 3]| -> Vec<&[f32; kks_liquid::system::DUMP_FLOATS]> {
            all.iter().filter(|q| (f64::from(q[0]) - c[0]).powi(2) + (f64::from(q[1]) - c[1]).powi(2) + (f64::from(q[2]) - c[2]).powi(2) < 0.03 * 0.03).collect()
        };
        for _ in 0..6 {
            let near = within(cen);
            if near.is_empty() {
                break;
            }
            let m = near.len() as f64;
            cen = near.iter().fold([0.0f64; 3], |a, q| [a[0] + f64::from(q[0]) / m, a[1] + f64::from(q[1]) / m, a[2] + f64::from(q[2]) / m]);
        }
        let near = within(cen);
        ring.fewest = ring.fewest.min(near.len());
        ring.most = ring.most.max(all.len());
        let m = near.len() as f64;
        let (mut along, mut across) = (0.0f64, 0.0f64);
        for q in &near {
            let d = [f64::from(q[0]) - cen[0], f64::from(q[1]) - cen[1], f64::from(q[2]) - cen[2]];
            along += d[0] * d[0] / m;
            across += 0.5 * (d[1] * d[1] + d[2] * d[2]) / m;
        }
        let volume: f64 = near.iter().map(|q| f64::from(q[4]) / f64::from(c.rho)).sum();
        ring.radius = (3.0 * volume / (4.0 * std::f64::consts::PI)).cbrt();
        shape.push((t, (along - across) / (ring.radius * ring.radius)));
        if std::env::var("LIQUID_DROP_TRACE").is_ok() {
            println!("drop {}: t {t:.4} s, {} particles, shape {:+.4}", c.name, near.len(), shape.last().unwrap().1);
        }
        // LIQUID_DROP_FRAMES=file: every 12th frame's particles (time, position and velocity about the centre) for a look
        if let Ok(path) = std::env::var("LIQUID_DROP_FRAMES") {
            if (frame - started) % 12 == 0 {
                use std::io::Write;
                let mut f = std::fs::OpenOptions::new().create(true).append(true).open(&path).unwrap();
                let vm = all.iter().fold([0.0f64; 3], |a, q| [a[0] + f64::from(q[10]) / n, a[1] + f64::from(q[11]) / n, a[2] + f64::from(q[12]) / n]);
                for q in &all {
                    writeln!(f, "{t:.4},{},{},{},{},{},{},{}", f64::from(q[0]) - cen[0], f64::from(q[1]) - cen[1], f64::from(q[2]) - cen[2], f64::from(q[10]) - vm[0], f64::from(q[11]) - vm[1], f64::from(q[12]) - vm[2], q[4]).unwrap();
                }
            }
        }
    }
    assert_eq!(lq_destroy(), LQ_OK);
    assert_eq!(warp.check("after destroy"), 0);
    if shape.len() < 8 {
        return ring;
    }
    // the deformation left: the last fifth's mean over the first value
    ring.start = shape[0].1;
    let tail = &shape[shape.len() * 4 / 5..];
    ring.end = tail.iter().map(|s| s.1).sum::<f64>() / tail.len() as f64;
    ring.left = if ring.start.abs() > 1e-9 { ring.end / ring.start } else { 0.0 };
    // the ringing about round (0) and its decay, from the swings that stand out of the noise (0.005; the shape's frame to
    // frame jitter is some 0.001): its extrema past that, alternating in sign (of a run of one sign the largest), half a
    // period apart; the decay a straight line through their logarithms. Both from the swings after the first: the slug's
    // own deformation (some 0.15 - 0.25) first relaxes nearly without swinging past round, nonlinearly, and the ringing that
    // follows is a few hundredths
    let floor = 0.005;
    // a frame the liquid took no substep in repeats the last shape: the plateau hid an extremum from the test below
    let mut moving = shape.clone();
    moving.dedup_by(|b, a| b.1 == a.1);
    let shape = moving;
    let mut swings: Vec<(f64, f64)> = Vec::new();
    for w in shape.windows(3) {
        let (a, b, d) = (w[0].1, w[1].1, w[2].1);
        if (b - a) * (d - b) < 0.0 && b.abs() > floor {
            match swings.last_mut() {
                Some(last) if last.1.signum() == b.signum() => {
                    if b.abs() > last.1.abs() {
                        *last = (w[1].0, b);
                    }
                }
                _ => swings.push((w[1].0, b)),
            }
        }
    }
    if swings.len() >= 4 {
        swings.remove(0);
    }
    if swings.len() >= 2 {
        let span = swings[swings.len() - 1].0 - swings[0].0;
        if span > 0.0 {
            ring.omega = std::f64::consts::PI * (swings.len() - 1) as f64 / span;
        }
    }
    if swings.len() >= 3 {
        let k = swings.len() as f64;
        let peaks: Vec<(f64, f64)> = swings.iter().map(|s| (s.0, s.1.abs().ln())).collect();
        let (st, sl) = peaks.iter().fold((0.0, 0.0), |a, p| (a.0 + p.0, a.1 + p.1));
        let (mt, ml) = (st / k, sl / k);
        let (num, den) = peaks.iter().fold((0.0, 0.0), |a, p| (a.0 + (p.0 - mt) * (p.1 - ml), a.1 + (p.0 - mt) * (p.0 - mt)));
        if den > 0.0 {
            ring.decay = -num / den;
        }
    }
    ring
}
