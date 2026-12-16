//! LIQUID_ONLY=jet (design section 66): a jet breaks up as Rayleigh and Plateau's instability says. Gravity off (settings[23]
//! = 0), a nozzle of radius a = 4.5 mm lets out a steady jet along +x at 1 m/s for 1.6 s; the particles' own noise seeds the
//! instability. Its cross-section's radius along the jet (the volume in 3 mm slabs) grows as e^(sigma x / v) from the noise
//! to breakup; the fastest growing mode (Weber 1931, as Eggers & Villermaux 2008 give it): sigma = sqrt(gamma / (rho a^3)) /
//! (sqrt(8) + 6 Oh), its wavelength lambda = 2 pi a sqrt(2 + 3 sqrt(2) Oh), Oh = mu / sqrt(rho gamma a); one drop a
//! wavelength, (6 a^2 lambda)^(1/3) across (1.89 x the jet's diameter for a thin liquid). Printed per liquid, once the jet
//! is steady: the growth rate (from the radius' spread along the intact jet, a straight line through its logarithm), the
//! dominant wavelength (the radius' autocorrelation's first peak), the intact length, the drops' median diameter and the
//! particles off the jet near the nozzle (a spray there is the jet flying apart at the nozzle). Asserted: no spray
//! near the nozzle, water's drops within 15 % of their size (a viscous jet's long ligaments are now and then counted as one
//! drop). Printed (from run to run they scatter by a fifth): the growth rate (water's a quarter to a third under Weber's,
//! the 0.05 Pa s liquid's within a fifth: water at 1.5 mm is damped by the method, XSPH and the density solve, more than by
//! its own viscosity), the wavelength, the intact length (L/D 50 - 90: the particles' noise seeds the
//! instability some 3 x as strongly as a laboratory nozzle does) and, per drop, the lone particles a pinch leaves (a thread
//! thinner than a particle does not draw into one satellite: some 8 for water, 2 for the viscous liquid).
//! LIQUID_JET=water,viscous picks; LIQUID_JET_TRACE the radius profile.

use crate::common::*;
use crate::view::*;
use kks_liquid::*;

const FLOOR: i32 = 93;

struct Case {
    name: &'static str,
    rho: f32,
    mu: f32,
    gamma: f32,
}

pub fn a_jet_breaks_up() {
    let cases = [Case { name: "water", rho: 998.0, mu: 0.001, gamma: 0.0728 }, Case { name: "viscous", rho: 1012.0, mu: 0.05, gamma: 0.06 }];
    let only = std::env::var("LIQUID_JET").unwrap_or_default();
    std::env::set_var("LIQUID_FPS", "240");
    let mut failed = Vec::new();
    for c in cases.iter().filter(|c| only.is_empty() || only.split(',').any(|s| s.trim() == c.name)) {
        if let Some(problem) = unsafe { one(c) } {
            failed.push(problem);
        }
    }
    std::env::remove_var("LIQUID_FPS");
    assert!(failed.is_empty(), "{failed:?}");
}

const A: f64 = 0.0045; // the nozzle's radius
const V: f32 = 1.0; // the jet's speed
const SLAB: f64 = 0.003;

unsafe fn one(c: &Case) -> Option<String> {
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
    settings[19] = 1.5;
    settings[20] = 262144.0;
    settings[22] = 1.0;
    settings[23] = 0.0; // weightless
    assert_eq!(lq_settings(settings.as_ptr(), 24), LQ_OK);
    let liquid: [f32; 18] = [c.rho, c.mu, c.mu, 0.0, 1.0, c.gamma, 0.0, 0.0, 0.0, 0.0, 0.3, 0.6, 1.0, 0.0, 0.0, 1.5, 0.0, 0.0];
    assert_eq!(lq_set_type(1, liquid.as_ptr(), 18), LQ_OK);
    let cam = Camera::new([0.3, 1.0, -0.6], [0.3, 1.0, 0.0], [0.0, 1.0, 0.0], 256, 256);
    let fps = test_fps().round() as i32;
    let (rho, gamma, mu) = (f64::from(c.rho), f64::from(c.gamma), f64::from(c.mu));
    let oh = mu / (rho * gamma * A).sqrt();
    let sigma = (gamma / (rho * A.powi(3))).sqrt() / (8f64.sqrt() + 6.0 * oh);
    let lambda = 2.0 * std::f64::consts::PI * A * (2.0 + 3.0 * 2f64.sqrt() * oh).sqrt();
    let drop = (6.0 * A * A * lambda).cbrt();
    // what is measured: from 0.9 s on (the jet's head well away, a stretch of broken jet behind it), every 6th frame, the medians
    let (mut growth, mut wave, mut intact, mut drops, mut spray, mut samples) = (Vec::new(), Vec::new(), Vec::new(), Vec::new(), 0usize, 0usize);
    let trace = std::env::var_os("LIQUID_JET_TRACE").is_some();
    for frame in 0..(1.6 * f64::from(fps)) as i32 {
        let mut e = [0.0f32; 16];
        e[0] = 17.0;
        e[1] = 1.0;
        e[2..5].copy_from_slice(&[0.0, 1.0, 0.0]);
        e[5..8].copy_from_slice(&[1.0, 0.0, 0.0]);
        e[8] = (std::f64::consts::PI * A * A * f64::from(V) * 1000.0) as f32; // L/s
        e[9] = V;
        e[14] = 1.5;
        frame_boxes(&mut warp, &heap, &owners, records, tlas, frame, &e, &[], &cam);
        let t = f64::from(frame) / f64::from(fps);
        if t < 0.9 || frame % 6 != 0 {
            continue;
        }
        let p: Vec<_> = [0, 1].iter().flat_map(|&l| dump(l)).collect();
        // the volume in slabs along the jet, up to the jet's head (what left the nozzle by now)
        let n = (f64::from(V) * t / SLAB) as usize;
        let mut vol = vec![0.0f64; n];
        for q in &p {
            let x = f64::from(q[0]);
            if x >= 0.0 && ((x / SLAB) as usize) < n {
                vol[(x / SLAB) as usize] += f64::from(q[4]) / rho;
            }
        }
        let radius: Vec<f64> = vol.iter().map(|v| (v / (std::f64::consts::PI * SLAB)).sqrt()).collect();
        // intact: up to the first slab with nothing in it (past the nozzle's first centimetre)
        let start = (0.01 / SLAB) as usize;
        let broken = (start..n).find(|&i| vol[i] <= 0.0).unwrap_or(n);
        let length = broken as f64 * SLAB;
        intact.push(length);
        // the spray near the nozzle: particles over 2 a off the axis in the first 10 cm
        spray += p.iter().filter(|q| f64::from(q[0]) < 0.1 && ((f64::from(q[1]) - 1.0).powi(2) + f64::from(q[2]).powi(2)).sqrt() > 2.0 * A).count();
        samples += 1;
        // the growth: the radius' spread (rms about the jet's own radius) in windows of 5 cm along the intact jet, a straight
        // line through its logarithm against x, over the part where it is past the noise and before the pinch (its last
        // fifth left out)
        let window = (0.05 / SLAB) as usize;
        let mut points = Vec::new();
        let mut w = start;
        while w + window <= (broken * 4 / 5).max(start) {
            let seg = &radius[w..w + window];
            let mean = seg.iter().sum::<f64>() / seg.len() as f64;
            let rms = (seg.iter().map(|r| (r - mean).powi(2)).sum::<f64>() / seg.len() as f64).sqrt();
            if rms > 0.0 {
                points.push(((w as f64 + 0.5 * window as f64) * SLAB, rms.ln()));
            }
            w += window / 2;
        }
        // past the noise: the windows over three times the first one's spread (the slabs' own sampling, some 56 particles
        // in each, is a percent of the radius: from it to the pinch the fit's first part was flat)
        let floor = points.first().map(|p| p.1).unwrap_or(0.0);
        let points: Vec<(f64, f64)> = points.into_iter().filter(|p| p.1 > floor + 3f64.ln()).collect();
        if points.len() >= 3 {
            let k = points.len() as f64;
            let (mx, my) = (points.iter().map(|p| p.0).sum::<f64>() / k, points.iter().map(|p| p.1).sum::<f64>() / k);
            let (num, den) = points.iter().fold((0.0, 0.0), |a, p| (a.0 + (p.0 - mx) * (p.1 - my), a.1 + (p.0 - mx).powi(2)));
            if den > 0.0 {
                growth.push(num / den * f64::from(V));
            }
        }
        // the wavelength: the radius' autocorrelation over the intact jet's last half, its first peak past a quarter of the
        // predicted wavelength
        let (lo, hi) = (broken / 2, broken);
        if hi > lo + 20 {
            let seg = &radius[lo..hi];
            let mean = seg.iter().sum::<f64>() / seg.len() as f64;
            let d: Vec<f64> = seg.iter().map(|r| r - mean).collect();
            let ac = |lag: usize| d.iter().zip(d.iter().skip(lag)).map(|(a, b)| a * b).sum::<f64>();
            let from = ((0.25 * lambda / SLAB) as usize).max(2);
            let mut best = (0usize, f64::MIN);
            let mut rising = false;
            for lag in from..(d.len() / 2) {
                let (a, b) = (ac(lag), ac(lag + 1));
                if b > a {
                    rising = true;
                } else if rising && a > 0.0 {
                    best = (lag, a);
                    break;
                }
            }
            if best.0 > 0 {
                wave.push(best.0 as f64 * SLAB);
            }
        }
        // the drops past the break: pieces of the particles there, their volumes as diameters
        let beyond: Vec<_> = p.iter().filter(|q| f64::from(q[0]) > length + 0.01).copied().collect();
        if !beyond.is_empty() {
            let (pieces, _) = pieces_volumes(&beyond, 0.0035);
            for v in pieces {
                drops.push((6.0 * v / f64::from(rho) / std::f64::consts::PI).cbrt());
            }
        }
        if trace {
            println!("jet {}: t {t:.3} s, intact {:.1} cm, radius every 1.5 cm (mm): {}", c.name, length * 100.0, radius.iter().step_by(5).map(|r| format!("{:.1}", r * 1e3)).collect::<Vec<_>>().join(" "));
        }
    }
    assert_eq!(lq_destroy(), LQ_OK);
    assert_eq!(warp.check("after destroy"), 0);
    let median = |v: &mut Vec<f64>| -> f64 {
        if v.is_empty() {
            return f64::NAN;
        }
        v.sort_by(|a, b| a.partial_cmp(b).unwrap());
        v[v.len() / 2]
    };
    let (g, l, i) = (median(&mut growth), median(&mut wave), median(&mut intact));
    // drops: the ones of at least a fifth of the predicted volume (satellites and lone particles apart)
    let mut main: Vec<f64> = drops.iter().cloned().filter(|d| d.powi(3) > 0.2 * drop.powi(3)).collect();
    // the smaller: a lone particle (one particle's volume d^3, 1.86 mm across as a sphere), or a satellite (more)
    let particle = (6.0 * 1.5e-3f64.powi(3) / std::f64::consts::PI).cbrt();
    let lone = drops.iter().filter(|d| d.powi(3) <= 1.5 * particle.powi(3)).count();
    let mut sats: Vec<f64> = drops.iter().cloned().filter(|d| d.powi(3) > 1.5 * particle.powi(3) && d.powi(3) <= 0.2 * drop.powi(3)).collect();
    let satellites = format!("{} lone particles and {} satellites ({:.1} mm across), per main drop", lone as f64 / main.len().max(1) as f64, sats.len() as f64 / main.len().max(1) as f64, {
        sats.sort_by(|a, b| a.partial_cmp(b).unwrap());
        sats.get(sats.len() / 2).copied().unwrap_or(f64::NAN) * 1e3
    });
    let dd = median(&mut main);
    // the wavelength the drops were cut at: each one a wavelength of the jet, pi a^2 lambda = pi D^3 / 6
    let cut = dd.powi(3) / (6.0 * A * A);
    let per = spray as f64 / samples.max(1) as f64;
    println!(
        "jet, {} (mu {} Pa s, gamma {} N/m, a {:.1} mm, {} m/s; Oh {oh:.4}): growth {g:.1} 1/s (Weber {sigma:.1}), wavelength {:.1} mm by the drops, {:.1} by the radius ({:.1}), intact {:.1} cm (L/D {:.0}), drops {:.1} mm across ({:.1}), {satellites}, {per:.1} particles off the jet in its first 10 cm",
        c.name,
        c.mu,
        c.gamma,
        A * 1e3,
        V,
        cut * 1e3,
        l * 1e3,
        lambda * 1e3,
        i * 100.0,
        i / (2.0 * A),
        dd * 1e3,
        drop * 1e3
    );
    if per > 2.0 {
        return Some(format!("{}: {per:.1} particles off the jet near the nozzle", c.name));
    }
    if c.mu < 0.01 && !((dd / drop - 1.0).abs() < 0.15) {
        return Some(format!("{}: drops {:.1} mm across, Rayleigh-Plateau's {:.1}", c.name, dd * 1e3, drop * 1e3));
    }
    None
}

/// Pieces of particles (closer than `reach` in one): their volumes' masses (kg) and how many
fn pieces_volumes(p: &[[f32; kks_liquid::system::DUMP_FLOATS]], reach: f32) -> (Vec<f64>, usize) {
    let n = p.len();
    let mut parent: Vec<usize> = (0..n).collect();
    fn find(parent: &mut [usize], mut a: usize) -> usize {
        while parent[a] != a {
            parent[a] = parent[parent[a]];
            a = parent[a];
        }
        a
    }
    let cell = |x: f32| (x / reach).floor() as i64;
    let mut grid: std::collections::HashMap<(i64, i64, i64), Vec<usize>> = std::collections::HashMap::new();
    for (i, q) in p.iter().enumerate() {
        grid.entry((cell(q[0]), cell(q[1]), cell(q[2]))).or_default().push(i);
    }
    for (i, q) in p.iter().enumerate() {
        let (cx, cy, cz) = (cell(q[0]), cell(q[1]), cell(q[2]));
        for dx in -1..=1 {
            for dy in -1..=1 {
                for dz in -1..=1 {
                    if let Some(list) = grid.get(&(cx + dx, cy + dy, cz + dz)) {
                        for &j in list {
                            if j > i && (q[0] - p[j][0]).powi(2) + (q[1] - p[j][1]).powi(2) + (q[2] - p[j][2]).powi(2) < reach * reach {
                                let (a, b) = (find(&mut parent, i), find(&mut parent, j));
                                if a != b {
                                    parent[a] = b;
                                }
                            }
                        }
                    }
                }
            }
        }
    }
    let mut mass: std::collections::HashMap<usize, f64> = std::collections::HashMap::new();
    for i in 0..n {
        let r = find(&mut parent, i);
        *mass.entry(r).or_insert(0.0) += f64::from(p[i][4]);
    }
    let count = mass.len();
    (mass.into_values().collect(), count)
}
