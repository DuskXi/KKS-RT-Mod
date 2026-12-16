//! LIQUID_ONLY=gel (design section 62): a drop with a gel's elastic network stays one drop and gains no energy in flight.
//! About 4 mL shot straight up (a nozzle 2 cm across, 2.5 m/s, 5 ms: a disc 2 cm across, 1.25 cm long), half a second in the
//! air (in free fall as if weightless), at 240 frames a second. Four liquids (0.05 Pa s, 0.06 N/m): no network; the 1 minute
//! coagulum's (the skin line's fit to Shi 2004: G 0.15 Pa, relaxing over 70 s, breaking at 3.9 Pa); a soft gel's (G 10 Pa,
//! 100 s, breaking at 100 Pa); a stiff one's, a mucus's (G 200 Pa, 100 s, breaking at 30 Pa). Each must stay whole (none of it
//! flies off), its centre must rise no higher than the jet's own ballistic top (0.82 m: an unstable stress gains energy) and
//! its shape must stay a drop's. The stiff one flew apart at the fine layer's 960 Hz until the layer took as many more
//! substeps as its network's waves need (the host: a substep under 0.15 of a wave's crossing of a particle spacing; at 0.31
//! it flew apart, at 0.20 it held; a 1000 Pa network still does not hold at 0.14).
//!
//! What it does not check yet, and why (printed, not asserted): the drop's l = 2 ringing. The jet leaves the nozzle over
//! 5 ms, so its first particles have lost g x 5 ms = 0.05 m/s by the time the last leave: the drop is squeezed along its
//! flight from the start, and flattens over the half second whatever its network. Without a network it rings at 24.6 rad/s
//! (Rayleigh's 8 gamma / (rho R^3): 22.5 for R = 1 cm) since the continuum surface force (design section 64; with the pair
//! cohesion it settled after a quarter of a swing, section 63); the stiff gel at 128.7 rad/s, Lamb 1882's elastic sphere
//! (w^2 = 7 G / (rho R^2) for l = 2) with the surface tension's added 122. Gray, Monaghan & Swift 2001's artificial stress
//! (against SPH's tensile instability) was tried and changed nothing here once the substeps were short enough: left out.
//! LIQUID_GEL=G,lambda,breaking runs one drop of any network to look at (LIQUID_GEL_RATE the substeps a second).

use crate::common::*;
use crate::view::*;
use kks_liquid::*;

const FLOOR: i32 = 89;

struct Flight {
    omega: f64,
    radius: f64,
    highest: f64,
    fewest: usize,
    most: usize,
    flattest: f64,
}

pub fn a_gel_drop_stays_whole() {
    std::env::set_var("LIQUID_FPS", "240");
    if let Ok(v) = std::env::var("LIQUID_GEL") {
        let p: Vec<f32> = v.split(',').filter_map(|x| x.trim().parse().ok()).collect();
        let f = unsafe { one(p.first().copied().unwrap_or(0.0), p.get(1).copied().unwrap_or(100.0), p.get(2).copied().unwrap_or(0.0)) };
        println!("gel {v}: rings at {:.1} rad/s (R {:.2} cm), centre up to {:.3} m, {} - {} particles, shape at most {:.3}", f.omega, f.radius * 100.0, f.highest, f.fewest, f.most, f.flattest);
        std::env::remove_var("LIQUID_FPS");
        return;
    }
    let networks = [
        ("no network", 0.0f32, 100.0f32, 0.0f32),
        ("the coagulum", 0.15, 70.0, 3.9),
        ("a soft gel", 10.0, 100.0, 100.0),
        ("a stiff gel", 200.0, 100.0, 30.0),
    ];
    let top = 0.5 + 2.5f64 * 2.5 / (2.0 * 9.81);
    let mut failed = Vec::new();
    for (name, g, lambda, breaking) in networks {
        let f = unsafe { one(g, lambda, breaking) };
        println!(
            "gel, {name} (G {g} Pa, {lambda} s, breaking at {breaking} Pa): centre up to {:.3} m (the jet's top {top:.3}), {} - {} particles in the drop, its shape at most {:.3}; rings at {:.1} rad/s (R {:.2} cm; Rayleigh {:.1})",
            f.highest,
            f.fewest,
            f.most,
            f.flattest,
            f.omega,
            f.radius * 100.0,
            (8.0 * 0.06 / (1012.0 * f.radius.powi(3))).sqrt()
        );
        if f.highest > top + 0.03 || f.fewest * 50 < f.most * 49 || f.flattest > 0.5 {
            failed.push(name);
        }
    }
    std::env::remove_var("LIQUID_FPS");
    assert!(failed.is_empty(), "drops that did not stay whole or gained energy: {failed:?}");
}

/// One drop's flight
unsafe fn one(shear_modulus: f32, relaxation: f32, breaking: f32) -> Flight {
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
    let mut settings = [0.0f32; 23];
    settings[..18].copy_from_slice(&[1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 30.0, 200.0, -50.0, 0.05, 0.8, 1.0, 0.0, 1.0, 1.0]);
    settings[18] = 1.0;
    settings[19] = 1.5;
    settings[20] = 65536.0;
    settings[22] = 1.0;
    // LIQUID_GEL_RATE: the substeps a second (480; a look at the time step's part in a network's stability)
    if let Some(rate) = std::env::var("LIQUID_GEL_RATE").ok().and_then(|v| v.parse::<f32>().ok()) {
        settings[3] = rate;
    }
    assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
    let gel: [f32; 21] =
        [1012.0, 0.05, 0.05, 0.0, 1.0, 0.06, 0.0, 0.0, 0.0, 0.0, 0.9, 0.9, 0.85, 1.0, 0.0, 1.5, 0.0, 0.0, shear_modulus, relaxation, breaking];
    assert_eq!(lq_set_type(1, gel.as_ptr(), 21), LQ_OK);
    let cam = Camera::new([0.0, 0.7, -0.6], [0.0, 0.7, 0.0], [0.0, 1.0, 0.0], 256, 256);
    let fps = test_fps().round() as i32;
    let mut shape: Vec<(f64, f64)> = Vec::new(); // (time, second moment along the flight less across it, over R^2)
    let mut flight = Flight { omega: 0.0, radius: 0.0, highest: 0.0, fewest: usize::MAX, most: 0, flattest: 0.0 };
    let started = 2;
    for frame in 0..(0.6 * f64::from(fps)) as i32 {
        let mut e = [0.0f32; 16];
        e[0] = 15.0;
        e[1] = 1.0;
        e[2..5].copy_from_slice(&[0.0, 0.5, 0.0]);
        e[5..8].copy_from_slice(&[0.0, 1.0, 0.0]);
        // a nozzle 2 cm across: 2.5 m/s through pi (1 cm)^2, for 5 ms
        e[8] = std::f32::consts::PI * 0.01 * 0.01 * 2.5 * 1000.0;
        e[9] = 2.5;
        e[14] = 1.5;
        e[15] = 0.005;
        let emit: &[f32] = if frame >= started { &e } else { &[] };
        frame_boxes(&mut warp, &heap, &owners, records, tlas, frame, emit, &[], &cam);
        let t = f64::from(frame - started) / f64::from(fps);
        if t < 0.03 {
            continue; // the jet still leaving the nozzle
        }
        let all: Vec<_> = [0, 1].iter().flat_map(|&l| dump(l)).collect();
        let drop: Vec<_> = all.iter().filter(|q| q[3] == 1.0 && q[1] > 0.05).collect();
        if drop.len() < 50 {
            break; // landed
        }
        let n = drop.len() as f64;
        let c = drop.iter().fold([0.0f64; 3], |a, q| [a[0] + f64::from(q[0]) / n, a[1] + f64::from(q[1]) / n, a[2] + f64::from(q[2]) / n]);
        // the drop: the particles within 3 cm of its centre (what flew off is not in it)
        let near = drop.iter().filter(|q| (f64::from(q[0]) - c[0]).powi(2) + (f64::from(q[1]) - c[1]).powi(2) + (f64::from(q[2]) - c[2]).powi(2) < 0.03 * 0.03).count();
        flight.fewest = flight.fewest.min(near);
        flight.most = flight.most.max(all.len());
        flight.highest = flight.highest.max(c[1]);
        let (mut along, mut across) = (0.0f64, 0.0f64);
        for q in &drop {
            let d = [f64::from(q[0]) - c[0], f64::from(q[1]) - c[1], f64::from(q[2]) - c[2]];
            along += d[1] * d[1] / n;
            across += 0.5 * (d[0] * d[0] + d[2] * d[2]) / n;
        }
        let volume: f64 = drop.iter().map(|q| f64::from(q[4]) / 1012.0).sum();
        flight.radius = (3.0 * volume / (4.0 * std::f64::consts::PI)).cbrt();
        let s = (along - across) / (flight.radius * flight.radius);
        flight.flattest = flight.flattest.max(s.abs());
        shape.push((t, s));
        if std::env::var("LIQUID_GEL_TRACE").is_ok() {
            println!("gel G {shear_modulus} lambda {relaxation}: t {t:.4} s, {} particles ({near} near), centre y {:.3}, shape {s:+.4}", drop.len(), c[1]);
        }
    }
    assert_eq!(lq_destroy(), LQ_OK);
    assert_eq!(warp.check("after destroy"), 0);
    // the ringing: zero crossings (placed between frames) of the shape about its mean
    let mean = shape.iter().map(|s| s.1).sum::<f64>() / shape.len().max(1) as f64;
    let mut crossings = Vec::new();
    for w in shape.windows(2) {
        let (a, b) = (w[0].1 - mean, w[1].1 - mean);
        if a == 0.0 || a.signum() != b.signum() {
            crossings.push(w[0].0 + (w[1].0 - w[0].0) * a / (a - b));
        }
    }
    if crossings.len() >= 2 {
        flight.omega = std::f64::consts::PI * (crossings.len() - 1) as f64 / (crossings[crossings.len() - 1] - crossings[0]);
    }
    flight
}
