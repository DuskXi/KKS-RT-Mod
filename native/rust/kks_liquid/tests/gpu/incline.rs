//! LIQUID_ONLY=incline (design section 59): the attached layer's columns run as steady films of their own liquid. A few
//! millilitres poured (for 1 s, 0.1 m/s) onto a still plate 20 x 20 cm tilted theta, 3 s. A column's height H, what drives it
//! along the plate (gravity and the layer's forces: the dump's) and so its wall stress tau_w = rho H |a| fix how fast a
//! steady film of its liquid runs (film::mean_speed: the velocity profile integrated across the height, from the liquid's
//! own law, the shaders' YieldViscosity). Each column inside the layer (no contact line: its wedge and pinning are not
//! the film's) is set beside it: its speed over that. Three liquids: a Newtonian one (1 Pa s, the measurement's own check:
//! the layer had the Nusselt film right; 6 mL at 20 degrees), and semen (body-fluids.yaml: Cross 30 / 0.05 Pa s, K 20 s,
//! n 0.8; yield stress 3.9 Pa), 6 mL at 20 degrees and 3 mL at 40. The columns whose stress is under the yield stress must
//! stand (the Bingham film: still while rho g_t H < tau_y). Only flows that are nearly steady can be judged so: 6 mL of
//! semen at 60 degrees (3 - 4 mm, its film 70 - 370 mm/s) was still speeding up as it ran off the plate, its columns at
//! 0.2 - 1.7 of the steady film's speed before and after. And (design section 67) a gel whose network (G 20 Pa, 100 s,
//! breaking at 4 Pa) its columns step as Maxwell elements: at 5 degrees under its breaking stress, it must stand (a creep of
//! H tau / (2 G lambda), micrometres a second); at 30 degrees past it, run as a Bingham film with the breaking stress for its
//! yield stress; and at 5 degrees softer and stiffer (G 5, 50 Pa) with the gravity switched off after 3 s, its network's
//! elastic sag springing back up the slope by H sigma / (2 G) (recoil5, recoil50).
//! LIQUID_INCLINE=newtonian,semen20,semen40,gel5,gel30,recoil5,recoil50 picks cases.

use crate::common::*;
use crate::edge::slab;
use crate::view::*;
use kks_liquid::film::{mean_speed, Law};
use kks_liquid::*;

const FLOOR: i32 = 92;
const PLATE: i32 = 93;

/// On the CPU: the film table the shaders read (film::table, read as FilmSteady reads it) gives the speed of the film's
/// profile integrated across its height, for water, a Newtonian 1 Pa s, a Bingham liquid, semen, liquefied semen and the
/// coagulum's elastic network in steady shear, films
/// 0.2 - 4 mm, wall stresses 1 mPa - 300 Pa; a Newtonian film is Nusselt's tau_w (H + 3 b) / (3 mu)
pub fn film_table_matches_its_profile() {
    use kks_liquid::film::{table, table_speed};
    let laws = [
        ("water", Law { mu0: 1.0e-3, mu_inf: 1.0e-3, time: 0.0, exponent: 1.0, yield_stress: 0.0, network_viscosity: 0.0, breaking_stress: 0.0 }),
        ("1 Pa s", Law { mu0: 1.0, mu_inf: 1.0, time: 0.0, exponent: 1.0, yield_stress: 0.0, network_viscosity: 0.0, breaking_stress: 0.0 }),
        ("Bingham", Law { mu0: 0.05, mu_inf: 0.05, time: 0.0, exponent: 1.0, yield_stress: 3.9, network_viscosity: 0.0, breaking_stress: 0.0 }),
        ("semen", Law { mu0: 30.0, mu_inf: 0.05, time: 20.0, exponent: 0.8, yield_stress: 3.9, network_viscosity: 0.0, breaking_stress: 0.0 }),
        ("semen.thin", Law { mu0: 0.010, mu_inf: 0.0045, time: 5.0, exponent: 1.0, yield_stress: 0.0, network_viscosity: 0.0, breaking_stress: 0.0 }),
        // the 1 minute coagulum as an elastic network (design section 62): G 0.15 Pa x lambda 70 s, breaking at 3.9 Pa
        ("semen gel", Law { mu0: 0.5, mu_inf: 0.05, time: 0.1, exponent: 0.8, yield_stress: 0.0, network_viscosity: 10.5, breaking_stress: 3.9 }),
    ];
    let mut worst = (0.0f64, String::new());
    for (name, law) in &laws {
        let t = table(law);
        for h in [0.2e-3, 0.5e-3, 1e-3, 2e-3, 4e-3] {
            let mut tau = 1e-3;
            while tau < 300.0 {
                let exact = mean_speed(law, h, 0.0, tau);
                let (got, _) = table_speed(&t, h, 0.0, tau);
                if exact > 1e-7 {
                    let err = (got / exact - 1.0).abs();
                    if err > worst.0 {
                        worst = (err, format!("{name}, {:.1} mm, {tau:.3} Pa: table {got:.3e}, profile {exact:.3e} m/s", h * 1e3));
                    }
                }
                tau *= 1.7;
            }
        }
        if law.yield_stress == 0.0 && law.time == 0.0 {
            // Nusselt, with slip
            let (got, _) = table_speed(&t, 1e-3, 1e-4, 2.0);
            let nusselt = 2.0 * (1e-3 + 3e-4) / (3.0 * law.mu0);
            assert!((got / nusselt - 1.0).abs() < 0.01, "{name}: {got} m/s for Nusselt's {nusselt}");
        }
    }
    println!("film table: at most {:.2} % from the profile ({})", worst.0 * 100.0, worst.1);
    assert!(worst.0 < 0.01, "the film table is {:.1} % off: {}", worst.0 * 100.0, worst.1);
}

struct Case {
    name: &'static str,
    angle: f32,
    flow: f32, // L/s, for 1 s
    liquid: [f32; 21],
}

pub fn films_on_an_incline() {
    let semen: [f32; 21] = [1020.0, 30.0, 0.05, 20.0, 0.8, 0.060, 0.0, 0.0, 0.0, 0.0, 0.92, 0.92, 0.86, 1.0, 0.0, 1.5, 3.9, 0.055, 0.0, 0.0, 0.0];
    let newtonian: [f32; 21] = [1260.0, 1.0, 1.0, 0.0, 1.0, 0.063, 0.0, 0.0, 0.0, 0.0, 0.5, 0.8, 0.3, 0.0, 0.0, 1.5, 0.0, 0.0, 0.0, 0.0, 0.0];
    // (design section 67) a gel: 0.5 Pa s, its network G 20 Pa, relaxing over 100 s, breaking at 4 Pa (the skin line's
    // estimate for the coagulum), no yield stress of its own
    let gel: [f32; 21] = [1030.0, 0.5, 0.5, 0.0, 1.0, 0.060, 0.0, 0.0, 0.0, 0.0, 0.92, 0.92, 0.86, 1.0, 0.0, 1.5, 0.0, 0.0, 20.0, 100.0, 4.0];
    let cases = [
        Case { name: "newtonian", angle: 20.0, flow: 0.006, liquid: newtonian },
        Case { name: "semen20", angle: 20.0, flow: 0.006, liquid: semen },
        Case { name: "semen40", angle: 40.0, flow: 0.003, liquid: semen },
        Case { name: "gel5", angle: 5.0, flow: 0.006, liquid: gel },
        Case { name: "gel30", angle: 30.0, flow: 0.003, liquid: gel },
        // its recoil: the gel at 5 degrees as gel5, softer and stiffer, its gravity then switched off
        Case { name: "recoil5", angle: 5.0, flow: 0.006, liquid: { let mut g = gel; g[18] = 5.0; g } },
        Case { name: "recoil50", angle: 5.0, flow: 0.006, liquid: { let mut g = gel; g[18] = 50.0; g } },
    ];
    let only = std::env::var("LIQUID_INCLINE").unwrap_or_default();
    let mut failed = Vec::new();
    for c in &cases {
        if !only.is_empty() && !only.split(',').any(|s| s.trim() == c.name) {
            continue;
        }
        if let Some(why) = unsafe { one(c) } {
            failed.push(format!("{}: {why}", c.name));
        }
    }
    assert!(failed.is_empty(), "the layer's columns are not their liquid's films: {}", failed.join("; "));
}

/// One case: None when the columns ran as their films (or there were too few to tell), else what was wrong
unsafe fn one(c: &Case) -> Option<String> {
    let mut warp = Warp::new();
    let heap = BridgeHeap::new(&warp.dev);
    let f = 2.0f32;
    let floor = Mesh::new(&warp, &heap, 0, vec![-f, 0.0, -f, f, 0.0, -f, f, 0.0, f, -f, 0.0, f], [0.0, 1.0, 0.0], vec![0, 2, 1, 0, 3, 2], vec![0.0, 0.0, 1.0, 0.0, 1.0, 1.0, 0.0, 1.0]);
    // the plate: 20 x 20 cm, 3 mm thick, its middle 0.2 m over the floor, turned theta about z: its top faces up and towards
    // -x, down the slope is -x
    let (mut p, ix, uv) = slab([0.0, 0.0, 0.0], [0.1, 0.0015, 0.1]);
    let (s, co) = c.angle.to_radians().sin_cos();
    let y0 = 0.2;
    for v in p.chunks_exact_mut(3) {
        let (x, y) = (v[0], v[1]);
        v[0] = co * x - s * y;
        v[1] = y0 + s * x + co * y;
    }
    let normal = [-s, co, 0.0];
    let plate = Mesh::new(&warp, &heap, 1, p, normal, ix, uv);
    let (floor_blas, _s0) = warp.blas(floor.gpu_positions.GetGPUVirtualAddress(), 4, 12, Some((floor.gpu_indices.GetGPUVirtualAddress(), 6)));
    let (plate_blas, _s1) =
        warp.blas(plate.gpu_positions.GetGPUVirtualAddress(), (plate.positions.len() / 3) as u32, 12, Some((plate.gpu_indices.GetGPUVirtualAddress(), plate.indices.len() as u32)));
    let identity = [1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0];
    let (tlas, _scratch, _instances) = warp.tlas_many(&[(&floor_blas, 0, 0x04, identity), (&plate_blas, 1, 0x04, identity)]);
    warp.run();
    let mut records = vec![0u32; 2 * RECORD_WORDS];
    for (k, slot) in [0u32, 1].into_iter().enumerate() {
        let at = k * RECORD_WORDS;
        records[at + 1] = slot;
        records[at + 7] = 4;
        for row in 0..3 {
            for col in 0..4 {
                records[at + 112 / 4 + row * 4 + col] = identity[row * 4 + col].to_bits();
                records[at + 160 / 4 + row * 4 + col] = identity[row * 4 + col].to_bits();
            }
        }
    }
    let table = upload(&warp.dev, as_bytes(&records));
    let owners = [floor.owner(FLOOR, 0), plate.owner(PLATE, 1)];
    std::env::set_var("LIQUID_DUMP", "1");
    assert_eq!(lq_create(&heap.create_info(&warp)), LQ_OK);
    let mut settings = [0.0f32; 23];
    settings[..18].copy_from_slice(&[1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 30.0, 200.0, -50.0, 0.05, 0.8, 1.0, 0.0, 1.0, 1.0]);
    settings[18] = 1.0;
    settings[19] = 1.5;
    settings[20] = 65536.0;
    settings[22] = 1.0;
    assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
    assert_eq!(lq_set_type(1, c.liquid.as_ptr(), 21), LQ_OK);
    // skin: advancing 95, receding 65 degrees, no slip
    let skin = [95.0f32, 65.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0];
    assert_eq!(lq_set_wetting(0, skin.as_ptr(), 8), LQ_OK);
    let law = Law {
        mu0: f64::from(c.liquid[1]),
        mu_inf: f64::from(c.liquid[2]),
        time: f64::from(c.liquid[3]),
        exponent: f64::from(c.liquid[4]),
        yield_stress: f64::from(c.liquid[16]),
        // a network's steady stress, min(G lambda gamma-dot, tau_b): what its column carries once it runs
        network_viscosity: f64::from(c.liquid[18]) * f64::from(c.liquid[19]),
        breaking_stress: if c.liquid[18] > 0.0 { f64::from(c.liquid[20]) } else { 0.0 },
    };
    let rho = f64::from(c.liquid[0]);
    // the nozzle 2 cm over the plate's upper part (6 cm up the slope from its middle), pouring along its normal
    let (ux, uy) = (0.06f32, 0.0015 + 0.02);
    let nozzle = [co * ux - s * uy, y0 + s * ux + co * uy, 0.0];
    let cam = Camera::new([0.0, 0.35, -0.35], [0.0, 0.2, 0.0], [0.0, 1.0, 0.0], 256, 256);
    let fps = test_fps().round() as i32;
    let mut worst: Option<String> = None;
    for frame in 0..3 * fps {
        let mut e = [0.0f32; 16];
        e[0] = 13.0;
        e[1] = 1.0;
        e[2..5].copy_from_slice(&nozzle);
        e[5..8].copy_from_slice(&[-normal[0], -normal[1], -normal[2]]);
        e[8] = c.flow;
        e[9] = 0.1;
        e[14] = 1.5;
        e[15] = 1.0;
        frame_boxes(&mut warp, &heap, &owners, table.GetGPUVirtualAddress(), tlas.GetGPUVirtualAddress(), frame, &e, &[], &cam);
        let t = f64::from(frame + 1) / f64::from(fps);
        if frame + 1 == fps * 3 / 2 || frame + 1 == fps * 9 / 4 || frame + 1 == fps * 3 {
            let columns: Vec<_> = dump(0).into_iter().chain(dump(1)).filter(|q| q[3] == 2.0 && q[14] == PLATE as f32).collect();
            let m = measure(&columns, &law, rho, [f64::from(normal[0]), f64::from(normal[1]), f64::from(normal[2])]);
            println!(
                "incline, {} at {:.0} degrees, {t:.2} s: {} columns on the plate ({} inside the layer; H {:.2} mm median); {} flowing: speed over its film's {:.2} median ({:.2} - {:.2} quartiles; film {:.2} mm/s median); {} under the yield stress: {:.3} mm/s at most",
                c.name,
                c.angle,
                columns.len(),
                m.inside,
                m.height * 1e3,
                m.ratios.len(),
                m.median,
                m.q1,
                m.q3,
                m.film * 1e3,
                m.held,
                m.held_fastest * 1e3
            );
            // the film's speed within a quarter, the held ones still (a creep of a tenth of a millimetre a second at most)
            if m.ratios.len() >= 20 && !(0.8..=1.25).contains(&m.median) {
                worst = Some(format!("{t:.2} s: the columns ran at {:.2} times their films' speed", m.median));
            }
            // (with a network, once its elastic sag has settled: five of its times 3 mu0 / (2 G) after the pour; a soft gel's
            // columns still sag a few tenths of a millimetre a second half a second after it)
            let g = f64::from(c.liquid[18]);
            // (the recoil cases are there for the recoil alone: a soft gel's sag, H rho H g_t / (2 G), 1.6 mm at G 5 Pa, moves a
            // column a tenth of a millimetre with a few percent of its height as its neighbours shift)
            let settled = (g <= 0.0 || t >= 1.0 + 5.0 * 3.0 * f64::from(c.liquid[1]) / (2.0 * g)) && !c.name.starts_with("recoil");
            if settled && m.held >= 5 && m.held_fastest > 1e-4 {
                worst = Some(format!("{t:.2} s: a column under the yield stress moved {:.2} mm/s", m.held_fastest * 1e3));
            }
        }
    }
    if c.name.starts_with("recoil") {
        // (design section 67) the network's elastic sag springs back: with the gravity switched off what held it is gone, and
        // each column comes back up the slope by H sigma / (2 G), sigma = rho g sin(theta) H (under the breaking stress here).
        // The columns' mean position along the slope, by mass, before and a second after
        let up = [f64::from(co), f64::from(s), 0.0]; // up the slope
        let along = |columns: &[[f32; kks_liquid::system::DUMP_FLOATS]]| -> f64 {
            let m: f64 = columns.iter().map(|q| f64::from(q[4])).sum();
            columns.iter().map(|q| f64::from(q[4]) * (f64::from(q[0]) * up[0] + (f64::from(q[1]) - f64::from(y0)) * up[1])).sum::<f64>() / m.max(1e-12)
        };
        let columns: Vec<_> = dump(0).into_iter().chain(dump(1)).filter(|q| q[3] == 2.0 && q[14] == PLATE as f32).collect();
        let before = along(&columns);
        let g_t = 9.81 * f64::from(s);
        let (g, tau_b) = (f64::from(c.liquid[18]), f64::from(c.liquid[20]));
        let m: f64 = columns.iter().map(|q| f64::from(q[4])).sum();
        let expected = columns.iter().map(|q| {
            let h = f64::from(q[5]);
            f64::from(q[4]) * h * (rho * g_t * h).min(tau_b) / (2.0 * g)
        }).sum::<f64>() / m.max(1e-12);
        let mut weightless = [0.0f32; 24];
        weightless[..18].copy_from_slice(&[1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 30.0, 200.0, -50.0, 0.05, 0.8, 1.0, 0.0, 1.0, 1.0]);
        weightless[18] = 1.0;
        weightless[19] = 1.5;
        weightless[20] = 65536.0;
        weightless[22] = 1.0;
        weightless[23] = 0.0;
        assert_eq!(lq_settings(weightless.as_ptr(), 24), LQ_OK);
        for frame in 3 * fps..4 * fps {
            frame_boxes(&mut warp, &heap, &owners, table.GetGPUVirtualAddress(), tlas.GetGPUVirtualAddress(), frame, &[], &[], &cam);
        }
        let columns: Vec<_> = dump(0).into_iter().chain(dump(1)).filter(|q| q[3] == 2.0 && q[14] == PLATE as f32).collect();
        let back = along(&columns) - before;
        println!("incline, {} (G {g} Pa): its gravity off, the gel came back up the slope {:.3} mm (H sigma / (2 G): {:.3})", c.name, back * 1e3, expected * 1e3);
        // within a third (the layer's own capillary pressure moves its edges too)
        if !((back / expected - 1.0).abs() < 0.35) {
            worst = Some(format!("the gel came back {:.3} mm, its network's sag {:.3}", back * 1e3, expected * 1e3));
        }
    }
    assert_eq!(lq_destroy(), LQ_OK);
    assert_eq!(warp.check("after destroy"), 0);
    worst
}

struct Measured {
    inside: usize,
    height: f64,
    ratios: Vec<f64>,
    median: f64,
    q1: f64,
    q3: f64,
    film: f64,
    held: usize,
    held_fastest: f64,
}

/// The columns inside the layer set beside their liquid's steady film (at most 400 of them, evenly picked)
fn measure(columns: &[[f32; kks_liquid::system::DUMP_FLOATS]], law: &Law, rho: f64, n: [f64; 3]) -> Measured {
    let inside: Vec<_> = columns.iter().filter(|q| q[6] == 0.0 && q[5] > 0.0).collect();
    let step = (inside.len() / 400).max(1);
    let (mut ratios, mut films, mut heights) = (Vec::new(), Vec::new(), Vec::new());
    let (mut held, mut held_fastest) = (0usize, 0.0f64);
    let along = |v: [f64; 3]| -> [f64; 3] {
        let d = v[0] * n[0] + v[1] * n[1] + v[2] * n[2];
        [v[0] - d * n[0], v[1] - d * n[1], v[2] - d * n[2]]
    };
    let len = |v: [f64; 3]| (v[0] * v[0] + v[1] * v[1] + v[2] * v[2]).sqrt();
    for q in inside.iter().step_by(step) {
        let h = f64::from(q[5]);
        let a = along([f64::from(q[7]), f64::from(q[8]) - 9.81, f64::from(q[9])]);
        let tau_w = rho * h * len(a);
        let speed = len(along([f64::from(q[10]), f64::from(q[11]), f64::from(q[12])]));
        heights.push(h);
        // what holds a column: its yield stress and its network's breaking stress
        let resists = law.yield_stress + law.breaking_stress;
        if resists > 0.0 && tau_w < 0.7 * resists {
            held += 1;
            held_fastest = held_fastest.max(speed);
            continue;
        }
        if resists > 0.0 && tau_w < 1.5 * resists {
            continue; // near the yield stress the film's speed is too steep a function of the stress to judge a column by
        }
        let film = mean_speed(law, h, 0.0, tau_w);
        if film > 1e-4 {
            ratios.push(speed / film);
            films.push(film);
        }
    }
    let median = |v: &mut Vec<f64>, at: f64| -> f64 {
        if v.is_empty() {
            return 0.0;
        }
        v.sort_by(|a, b| a.partial_cmp(b).unwrap());
        v[((v.len() - 1) as f64 * at).round() as usize]
    };
    let mut r = ratios.clone();
    Measured {
        inside: inside.len(),
        height: median(&mut heights, 0.5),
        median: median(&mut r, 0.5),
        q1: median(&mut r, 0.25),
        q3: median(&mut r, 0.75),
        film: median(&mut films, 0.5),
        ratios,
        held,
        held_fastest,
    }
}
