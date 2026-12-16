//! LIQUID_ONLY=spread (design section 65): liquid set down on a level floor against what physics says it does there, each
//! with one law at work and the others out of the way. Asserted: Huppert's current and Nye's mound. Printed, not asserted
//! (open): the sessile drops, whose water the layer does not hold together on a floor without hysteresis.
//! - huppert: a Newtonian liquid (10 Pa s, 30 mL) poured gently onto a floor it wets almost completely (5 degrees, no
//!   hysteresis), its surface tension small (0.005 N/m: the theory has none): a viscous gravity current, its front at r_N =
//!   0.894 (rho g V^3 t / (3 mu))^(1/8) (Huppert 1982). Its radius at 1, 2, 4, 8 s, its growth exponent between 2 and 8 s.
//! - nye: a Bingham liquid (yield stress 20 Pa, 1 Pa s, 30 mL) on the same floor: it spreads until the floor's shear stress
//!   rho g h |dh/dr| is the yield stress everywhere, a mound h^2 = 2 tau_y (R - r) / (rho g) (Nye 1952), its radius R =
//!   (15 V / (8 pi sqrt(2 tau_y / (rho g))))^(2/5) and height sqrt(2 tau_y R / (rho g)) (38 mm, 12.4 mm), its surface
//!   tension as small.
//! - sessile: water drops of 0.3, 3 and 30 mL on a floor at 74 degrees (the skin's estimate), no hysteresis: each as the
//!   Young-Laplace equation shapes it (integrated here from its apex, its apex curvature shot to the volume), small ones
//!   spherical caps, large ones puddles 2 l_c sin(theta / 2) high, each set down from 3 mm at 2 cm/s. Printed the base
//!   radius and the height against it.
//! The measures from the particles read back: the footprint (2 mm squares under the attached particles) as a radius; the
//! height, the attached columns' H in the middle (within a fifth of the radius). LIQUID_SPREAD=huppert,nye,sessile picks.

use crate::common::*;
use crate::view::*;
use kks_liquid::*;

const FLOOR: i32 = 92;
const G: f64 = 9.81;

/// A drop's shape by the Young-Laplace equation (Bashforth & Adams): from its apex, arc length s, x' = cos phi, z' = sin
/// phi, phi' = 2 / b + z / l_c^2 - sin phi / x (z down from the apex, b the apex's radius of curvature), to phi = theta. Its
/// base radius, height and volume for an apex radius b
fn laplace(b: f64, lc: f64, theta: f64) -> (f64, f64, f64) {
    let ds = (b.min(lc) * 1e-3).max(1e-7);
    let (mut x, mut z, mut phi, mut v) = (0.0f64, 0.0f64, 0.0f64, 0.0f64);
    let f = |x: f64, z: f64, phi: f64| -> (f64, f64, f64) {
        let k = if x < 1e-12 { 1.0 / b } else { 2.0 / b + z / (lc * lc) - phi.sin() / x };
        (phi.cos(), phi.sin(), k)
    };
    for _ in 0..20_000_000 {
        if phi >= theta {
            break;
        }
        let (a1, b1, c1) = f(x, z, phi);
        let (a2, b2, c2) = f(x + 0.5 * ds * a1, z + 0.5 * ds * b1, phi + 0.5 * ds * c1);
        let (a3, b3, c3) = f(x + 0.5 * ds * a2, z + 0.5 * ds * b2, phi + 0.5 * ds * c2);
        let (a4, b4, c4) = f(x + ds * a3, z + ds * b3, phi + ds * c3);
        let dz = ds / 6.0 * (b1 + 2.0 * b2 + 2.0 * b3 + b4);
        let xn = x + ds / 6.0 * (a1 + 2.0 * a2 + 2.0 * a3 + a4);
        v += std::f64::consts::PI * 0.25 * (x + xn) * (x + xn) * dz;
        x = xn;
        z += dz;
        phi += ds / 6.0 * (c1 + 2.0 * c2 + 2.0 * c3 + c4);
    }
    (x, z, v)
}

/// The sessile drop of a volume: (base radius, height), the apex radius found by bisection on its logarithm
fn sessile(volume: f64, lc: f64, theta: f64) -> (f64, f64) {
    // (a puddle's apex is flat to exp(R / l_c): its radius of curvature astronomically large)
    let (mut lo, mut hi) = (1e-5f64.ln(), 1e40f64.ln());
    for _ in 0..80 {
        let mid = 0.5 * (lo + hi);
        let (_, _, v) = laplace(mid.exp(), lc, theta);
        if v < volume {
            lo = mid;
        } else {
            hi = mid;
        }
    }
    let (a, h, _) = laplace((0.5 * (lo + hi)).exp(), lc, theta);
    (a, h)
}

struct Case {
    name: &'static str,
    rho: f32,
    mu: f32,
    gamma: f32,
    yield_stress: f32,
    volume: f32, // m3
    angle: f32,  // degrees, advancing = receding
    times: &'static [f64],
}

/// The liquid on the floor about its attached columns' centre of mass: (its radius, its height, the share of the middle (a
/// fifth of the radius) it covers, the free particles). The radius: each column's distance and its own footprint's radius
/// sqrt(V / (pi H)), the 99th percentile (merged columns lie further apart than a particle spacing: 2 mm squares under them
/// took a thin layer's area for a third of what it is). The height: the columns' H in the middle
fn measure(p: &[[f32; kks_liquid::system::DUMP_FLOATS]], rho: f32) -> (f64, f64, f64, usize) {
    let attached: Vec<_> = p.iter().filter(|q| q[3] == 2.0 && q[5] > 0.0).collect();
    if attached.is_empty() {
        return (0.0, 0.0, 0.0, 0);
    }
    let m: f64 = attached.iter().map(|q| f64::from(q[4])).sum();
    let cx = attached.iter().map(|q| f64::from(q[0]) * f64::from(q[4])).sum::<f64>() / m;
    let cz = attached.iter().map(|q| f64::from(q[2]) * f64::from(q[4])).sum::<f64>() / m;
    let dist = |q: &[f32]| ((f64::from(q[0]) - cx).powi(2) + (f64::from(q[2]) - cz).powi(2)).sqrt();
    let mut reach: Vec<f64> = attached.iter().map(|q| dist(&q[..]) + (f64::from(q[4]) / f64::from(rho) / (std::f64::consts::PI * f64::from(q[5]))).sqrt()).collect();
    reach.sort_by(|a, b| a.partial_cmp(b).unwrap());
    let radius = reach[(reach.len() - 1) * 99 / 100];
    // the height: the median H of the columns in the middle (within a fifth of the radius), or with none there the 90th
    // percentile of all (a ring)
    let mut middle_h: Vec<f64> = attached.iter().filter(|q| dist(&q[..]) < 0.2 * radius).map(|q| f64::from(q[5])).collect();
    middle_h.sort_by(|a, b| a.partial_cmp(b).unwrap());
    let mut h: Vec<f64> = attached.iter().map(|q| f64::from(q[5])).collect();
    h.sort_by(|a, b| a.partial_cmp(b).unwrap());
    let height = if middle_h.is_empty() { h[(h.len() - 1) * 9 / 10] } else { middle_h[middle_h.len() / 2] };
    // the middle: its area covered by the columns' footprints there
    let inner = 0.2 * radius;
    let covered: f64 = attached.iter().filter(|q| dist(&q[..]) < inner).map(|q| f64::from(q[4]) / f64::from(rho) / f64::from(q[5])).sum();
    let middle = (covered / (std::f64::consts::PI * inner * inner)).min(1.0);
    (radius, height, middle, p.len() - p.iter().filter(|q| q[3] == 2.0).count())
}

pub fn liquid_spreads_on_a_floor() {
    let cases = [
        // (their theories leave the surface tension out: here a twelfth of a water's, its contact line's pull a sixtieth of the
        // current's weight; at 0.06 N/m it held the current back by a tenth, as at a Bond number rho g h^2 / gamma of 8 it does)
        Case { name: "huppert", rho: 1000.0, mu: 10.0, gamma: 0.005, yield_stress: 0.0, volume: 30e-6, angle: 5.0, times: &[1.0, 2.0, 4.0, 8.0] },
        Case { name: "nye", rho: 1000.0, mu: 1.0, gamma: 0.005, yield_stress: 20.0, volume: 30e-6, angle: 5.0, times: &[2.0, 4.0, 8.0] },
        Case { name: "sessile0.3", rho: 998.0, mu: 0.001, gamma: 0.0728, yield_stress: 0.0, volume: 0.3e-6, angle: 74.0, times: &[2.0, 4.0] },
        Case { name: "sessile3", rho: 998.0, mu: 0.001, gamma: 0.0728, yield_stress: 0.0, volume: 3e-6, angle: 74.0, times: &[2.0, 4.0] },
        Case { name: "sessile30", rho: 998.0, mu: 0.001, gamma: 0.0728, yield_stress: 0.0, volume: 30e-6, angle: 74.0, times: &[2.0, 4.0] },
    ];
    // the Young-Laplace integration: a small drop is a spherical cap (height a tan(theta / 2)); against scipy's solve_ivp
    // (rtol 1e-10) at an apex radius of 0.1 m, l_c 2.7 mm, 74 degrees: base 12.34 mm, height 3.4755 mm, 1.190 mL. (A puddle
    // tends to 2 l_c sin(theta / 2) only slowly, from above: its rim's curvature round the axis; 19 mL is still 3 % over)
    let (a, h) = sessile(1e-12, 1.0, 1.0);
    assert!((h / a - 0.5f64.tan()).abs() < 1e-3, "a small drop's cap: {a} {h}");
    let (a, h, v) = laplace(0.1, 2.7e-3, 74f64.to_radians());
    assert!((a / 12.34e-3 - 1.0).abs() < 0.005 && (h / 3.4755e-3 - 1.0).abs() < 0.005 && (v / 1.190e-6 - 1.0).abs() < 0.005, "Young-Laplace: {a} {h} {v}");
    let only = std::env::var("LIQUID_SPREAD").unwrap_or_default();
    let picked = |name: &str| only.is_empty() || only.split(',').any(|s| name.starts_with(s.trim()));
    unsafe {
        let mut warp = Warp::new();
        let heap = BridgeHeap::new(&warp.dev);
        let positions = vec![-5.0, 0.0, -5.0, 5.0, 0.0, -5.0, 5.0, 0.0, 5.0, -5.0, 0.0, 5.0];
        let uvs = vec![0.0, 0.0, 1.0, 0.0, 1.0, 1.0, 0.0, 1.0];
        let floor = Mesh::new(&warp, &heap, 0, positions, [0.0, 1.0, 0.0], vec![0, 2, 1, 0, 3, 2], uvs);
        let (blas, _blas_scratch) = warp.blas(floor.gpu_positions.GetGPUVirtualAddress(), 4, 12, Some((floor.gpu_indices.GetGPUVirtualAddress(), 6)));
        let (tlas, _tlas_scratch, _instances) = warp.tlas(&blas, 0, 0x04);
        warp.run();
        let (tlas, records) = (tlas.GetGPUVirtualAddress(), floor.record.GetGPUVirtualAddress());
        let owners = [floor.owner(FLOOR, 0)];
        std::env::set_var("LIQUID_DUMP", "1");
        assert_eq!(lq_create(&heap.create_info(&warp)), LQ_OK);
        let mut settings = [0.0f32; 23];
        settings[..18].copy_from_slice(&[1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 30.0, 200.0, -50.0, 0.05, 0.8, 0.0, 0.0, 1.0, 1.0]);
        settings[18] = 1.0;
        settings[19] = 1.5;
        settings[20] = 65536.0;
        settings[22] = 1.0;
        assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
        let cam = Camera::new([0.0, 0.35, 0.0], [0.0, 0.0, 0.0], [0.0, 0.0, -1.0], 256, 256);
        let fps = test_fps().round() as i32;
        let mut f = 0;
        let mut failed: Vec<String> = Vec::new();
        for c in cases.iter().filter(|c| picked(c.name)) {
            assert_eq!(lq_clear(), LQ_OK);
            let liquid: [f32; 18] = [c.rho, c.mu, c.mu, 0.0, 1.0, c.gamma, 0.0, 0.0, 0.0, 0.0, 0.3, 0.6, 1.0, 0.0, 0.0, 1.5, c.yield_stress, 0.0];
            assert_eq!(lq_set_type(1, liquid.as_ptr(), 18), LQ_OK);
            // the floor: advancing = receding (no hysteresis), nothing soaked up or dried
            let wetting = [c.angle, c.angle, 0.0f32, 0.0, 0.0, 0.0, 1.0, 0.0];
            assert_eq!(lq_set_wetting(0, wetting.as_ptr(), 8), LQ_OK);
            // poured: the currents from 1.5 cm over the floor, 0.2 m/s down, in a quarter of a second; the drops set down from
            // 3 mm at 2 cm/s, in a second (their impact would spread them thin first, and what the check asks is their shape at
            // rest)
            let drop = c.name.starts_with("sessile");
            let pour = if drop { 1.0f32 } else { 0.25 };
            let (above, speed) = if drop { (0.003f32, 0.02f32) } else { (0.015, 0.2) };
            let rate = c.volume / pour * 1000.0; // L/s
            let end = c.times.iter().cloned().fold(0.0f64, f64::max);
            let frames = ((f64::from(pour) + end) * f64::from(fps)).ceil() as i32 + 1;
            let lc = (f64::from(c.gamma) / (f64::from(c.rho) * G)).sqrt();
            let mut taken = 0usize;
            let mut seen: Vec<(f64, f64, f64)> = Vec::new();
            for k in 0..frames {
                let mut e = [0.0f32; 16];
                e[0] = 1.0;
                e[1] = 1.0;
                e[2..5].copy_from_slice(&[0.0, above, 0.0]);
                e[5..8].copy_from_slice(&[0.0, -1.0, 0.0]);
                e[8] = rate;
                e[9] = speed;
                e[14] = 1.5;
                e[15] = pour;
                let pouring = f64::from(k) < f64::from(pour) * f64::from(fps) + 2.0;
                frame(&mut warp, &heap, &owners, records, tlas, f, if pouring { &e } else { &[] }, &cam);
                f += 1;
                let t = f64::from(k) / f64::from(fps) - f64::from(pour);
                if taken < c.times.len() && t >= c.times[taken] {
                    let p = dump(1);
                    let (r, h, middle, free) = measure(&p, c.rho);
                    let v: f64 = p.iter().map(|q| f64::from(q[4])).sum::<f64>() / f64::from(c.rho);
                    println!("spread {}: t {t:.2} s, radius {:.1} mm, height {:.2} mm, the middle {:.0} % covered, {:.2} mL ({} particles, {free} free)", c.name, r * 1e3, h * 1e3, middle * 100.0, v * 1e6, p.len());
                    seen.push((t, r, h));
                    if std::env::var_os("LIQUID_SPREAD_TRACE").is_some() {
                        // by ring about the centre: columns, their H, radial speed and the layer's radial acceleration, the
                        // share with an open contact line
                        let att: Vec<_> = p.iter().filter(|q| q[3] == 2.0).collect();
                        let m: f32 = att.iter().map(|q| q[4]).sum();
                        let cx = att.iter().map(|q| q[0] * q[4]).sum::<f32>() / m;
                        let cz = att.iter().map(|q| q[2] * q[4]).sum::<f32>() / m;
                        // the columns furthest out: where they are, how heavy and high, how fast, what drives them
                        let mut far: Vec<_> = att.iter().map(|q| (((q[0] - cx).powi(2) + (q[2] - cz).powi(2)).sqrt(), *q)).collect();
                        far.sort_by(|a, b| b.0.partial_cmp(&a.0).unwrap());
                        for (d, q) in far.iter().take(4) {
                            println!("   far {:.1} mm: H {:.2} mm, mass {:.2} d^3, v ({:+.1} {:+.1} {:+.1}) mm/s, layer accel ({:+.3} {:+.3} {:+.3}), open {}", d * 1e3, q[5] * 1e3, q[4] / (c.rho * 1.5e-3f32.powi(3)), q[10] * 1e3, q[11] * 1e3, q[12] * 1e3, q[7], q[8], q[9], q[6]);
                        }
                        for ring in 0..12 {
                            let (lo, hi) = (ring as f32 * 0.005, (ring + 1) as f32 * 0.005);
                            let sel: Vec<_> = att
                                .iter()
                                .filter(|q| {
                                    let d = ((q[0] - cx).powi(2) + (q[2] - cz).powi(2)).sqrt();
                                    d >= lo && d < hi
                                })
                                .collect();
                            if sel.is_empty() {
                                continue;
                            }
                            let n = sel.len() as f32;
                            let radial = |a: f32, b: f32, q: &[f32]| {
                                let (dx, dz) = (q[0] - cx, q[2] - cz);
                                let d = (dx * dx + dz * dz).sqrt().max(1e-6);
                                (a * dx + b * dz) / d
                            };
                            let hm = sel.iter().map(|q| q[5]).sum::<f32>() / n;
                            let h0 = sel.iter().filter(|q| q[5] <= 0.0).count();
                            let vr = sel.iter().map(|q| radial(q[10], q[12], &q[..])).sum::<f32>() / n;
                            let ar = sel.iter().map(|q| radial(q[7], q[9], &q[..])).sum::<f32>() / n;
                            let open = sel.iter().filter(|q| q[6] > 0.0).count();
                            let mass = sel.iter().map(|q| q[4]).sum::<f32>() / n;
                            println!("   ring {:2}-{:2} mm: {:3} columns ({h0} with H 0, {open} open), H {:.2} mm, mass {:.2} d^3, radial speed {:+.2} mm/s, layer accel {:+.3} m/s2", ring * 5, ring * 5 + 5, sel.len(), hm * 1e3, mass / (c.rho * 1.5e-3f32.powi(3)), vr * 1e3, ar);
                        }
                    }
                    taken += 1;
                }
            }
            let v = f64::from(c.volume);
            if c.name == "huppert" {
                let rn = |t: f64| 0.894 * (f64::from(c.rho) * G * v.powi(3) * t / (3.0 * f64::from(c.mu))).powf(0.125);
                let rows: Vec<String> = seen.iter().map(|s| format!("{:.0} s {:.1} mm (Huppert {:.1})", s.0, s.1 * 1e3, rn(s.0) * 1e3)).collect();
                let (a, b) = (seen.iter().find(|s| s.0 >= 2.0).copied(), seen.last().copied());
                let exponent = match (a, b) {
                    (Some(a), Some(b)) if b.0 > a.0 && a.1 > 0.0 && b.1 > 0.0 => (b.1 / a.1).ln() / (b.0 / a.0).ln(),
                    _ => f64::NAN,
                };
                println!("spread, huppert (10 Pa s, 30 mL, 0.005 N/m, 5 degrees): {}; growth exponent {exponent:.3} (1/8 = 0.125); capillary height {:.2} mm", rows.join(", "), 2.0 * lc * (f64::from(c.angle).to_radians() / 2.0).sin() * 1e3);
                // within a tenth of Huppert's front at every time, growing as t^(1/8) give or take a quarter
                if seen.iter().any(|s| (s.1 / rn(s.0) - 1.0).abs() > 0.1) || !(exponent > 0.094 && exponent < 0.156) {
                    failed.push(format!("huppert: {} (exponent {exponent:.3})", rows.join(", ")));
                }
            } else if c.name == "nye" {
                let k = 2.0 * f64::from(c.yield_stress) / (f64::from(c.rho) * G);
                let radius = (15.0 * v / (8.0 * std::f64::consts::PI * k.sqrt())).powf(0.4);
                let height = (k * radius).sqrt();
                let last = seen.last().copied().unwrap_or((0.0, 0.0, 0.0));
                println!(
                    "spread, nye (20 Pa yield stress, 1 Pa s, 30 mL, 0.005 N/m): at {:.0} s radius {:.1} mm (Nye {:.1}), height {:.2} mm (Nye {:.2}); the radius at {}",
                    last.0,
                    last.1 * 1e3,
                    radius * 1e3,
                    last.2 * 1e3,
                    height * 1e3,
                    seen.iter().map(|s| format!("{:.0} s {:.1} mm", s.0, s.1 * 1e3)).collect::<Vec<_>>().join(", ")
                );
                // Nye's radius within a tenth, its height (the columns' in the middle) within a sixth
                if (last.1 / radius - 1.0).abs() > 0.1 || (last.2 / height - 1.0).abs() > 0.17 {
                    failed.push(format!("nye: radius {:.1} mm ({:.1}), height {:.2} mm ({:.2})", last.1 * 1e3, radius * 1e3, last.2 * 1e3, height * 1e3));
                }
            } else {
                let (a, h) = sessile(v, lc, f64::from(c.angle).to_radians());
                let last = seen.last().copied().unwrap_or((0.0, 0.0, 0.0));
                println!(
                    "spread, {} (water, {} degrees): at {:.0} s base radius {:.1} mm (Young-Laplace {:.1}), height {:.2} mm (Young-Laplace {:.2}; a puddle's 2 l_c sin(theta / 2) {:.2})",
                    c.name,
                    c.angle,
                    last.0,
                    last.1 * 1e3,
                    a * 1e3,
                    last.2 * 1e3,
                    h * 1e3,
                    2.0 * lc * (f64::from(c.angle).to_radians() / 2.0).sin() * 1e3
                );
            }
        }
        assert_eq!(lq_destroy(), LQ_OK);
        assert_eq!(warp.check("after destroy"), 0);
        assert!(failed.is_empty(), "off what physics says: {failed:?}");
    }
}
