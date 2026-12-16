//! The liquid as a continuum, on its own (no body): 30 mL of water in the fine layer (1.5 mm) poured onto a level floor, as
//! a jet (0 degrees) and as a spray (5 degrees), and two drops set down side by side, near enough to touch. A liquid spreads into one connected
//! puddle (scattered drops round it only where the spray landed apart), its height about 2 l_c sin(theta_e / 2); two drops
//! that touch become one. The checks measure from the particles read back: how many connected pieces (particles closer than
//! the kernel's radius h are one piece), the largest piece's share of the volume, its area (2 mm squares it covers) and its
//! mean height. LIQUID_ONLY=puddle; LIQUID_IMAGES: the floor from above.
//! LIQUID_PUDDLE_DRIP (design sections 39, 40): a slow stream (2 mL/s at 0.05 m/s) from LIQUID_DRIP_HEIGHT (1 m) onto the
//! floor: how far off its axis it falls, how its drops land and merge; LIQUID_DRIP_LIQUID semen (default), water, thick
//! (Newtonian 30 Pa s), noyield, syrup; LIQUID_DRIP_FRAMES the emitter's frames (2: one disc of liquid falling free, its
//! own motion and pieces printed); LIQUID_DRIP_HEAP its heap's radius and height; LIQUID_DRIP_EARLY the first frames;
//! LIQUID_DRIP_GAMMA, LIQUID_DRIP_SETTINGS (index=value) to vary them.

use crate::common::*;
use crate::view::*;
use kks_liquid::state::{MS_COUNT, STAT_COUNT};
use kks_liquid::*;

const FLOOR: i32 = 91;

/// Pieces of liquid: particles closer than `reach` in one piece (union-find over a hash grid). (volume share of the largest,
/// how many pieces, the largest's particles)
pub fn pieces(p: &[[f32; kks_liquid::system::DUMP_FLOATS]], reach: f32) -> (f32, usize, Vec<usize>) {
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
    let mut volume: std::collections::HashMap<usize, (f32, Vec<usize>)> = std::collections::HashMap::new();
    let total: f32 = p.iter().map(|q| q[4]).sum();
    for i in 0..n {
        let r = find(&mut parent, i);
        let e = volume.entry(r).or_insert((0.0, Vec::new()));
        e.0 += p[i][4];
        e.1.push(i);
    }
    let count = volume.len();
    let largest = volume.into_values().max_by(|a, b| a.0.partial_cmp(&b.0).unwrap()).unwrap_or((0.0, Vec::new()));
    (largest.0 / total.max(1e-12), count, largest.1)
}

/// The floor's report: pieces, the largest piece's area (2 mm squares under its particles) and mean height (its volume over
/// that area), the particles' nearest neighbours
fn report(name: &str, p: &[[f32; kks_liquid::system::DUMP_FLOATS]], rho: f32) -> (f32, usize, f32, f32) {
    let (share, count, largest) = pieces(p, 0.003);
    let mut squares = std::collections::HashSet::new();
    let mut volume = 0.0f32;
    for &i in &largest {
        squares.insert(((p[i][0] / 0.002).floor() as i64, (p[i][2] / 0.002).floor() as i64));
        volume += p[i][4] / rho;
    }
    let area = squares.len() as f32 * 0.002 * 0.002;
    let height = volume / area.max(1e-9);
    let attached = p.iter().filter(|q| q[3] == 2.0).count();
    println!(
        "{name}: {} particles ({attached} attached), {count} pieces, the largest {:.0} % of the volume over {:.1} cm2 ({:.1} cm across), mean height {:.2} mm",
        p.len(),
        share * 100.0,
        area * 1e4,
        2.0 * (area / std::f32::consts::PI).sqrt() * 100.0,
        height * 1e3
    );
    layer_report(name, p);
    (share, count, area, height)
}

pub fn puddles() {
    unsafe {
        let mut warp = Warp::new();
        let heap = BridgeHeap::new(&warp.dev);
        // a 10 x 10 m floor at y = 0 in the bridge's tables (a room mesh)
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
        let images = std::env::var_os("LIQUID_IMAGES").map(std::path::PathBuf::from);
        let mut settings = [0.0f32; 23];
        settings[..18].copy_from_slice(&[1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 30.0, 200.0, -50.0, 0.05, 0.8, 0.0, 0.0, 1.0, 1.0]);
        settings[18] = 1.0;
        settings[19] = 1.5;
        settings[20] = 65536.0;
        settings[21] = 0.0;
        settings[22] = 1.0;
        if let Some(hz) = std::env::var("LIQUID_PUDDLE_HZ").ok().and_then(|v| v.parse::<f32>().ok()) {
            settings[3] = hz; // the coarse layer's substeps a second (the fine one's twice that)
        }
        assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
        // water that asks for 1.5 mm (type 1); the floor wets as skin does (advancing 80, receding 50 degrees: theta_e 66,
        // a puddle 2 l_c sin(33) = 3.0 mm high)
        let mut water: [f32; 16] = [998.0, 0.001, 0.001, 0.0, 1.0, 0.0728, 0.01, 0.0, 50.0, 0.2, 0.3, 0.6, 1.0, 0.0, 0.05, 1.5];
        if let Some(g) = std::env::var("LIQUID_PUDDLE_GAMMA").ok().and_then(|v| v.parse::<f32>().ok()) {
            water[5] = g;
        }
        assert_eq!(lq_set_type(1, water.as_ptr(), 16), LQ_OK);
        // all of it (advancing, receding, capacity, sorptivity, dry rate, porosity, spread anisotropy, slip length): a check
        // run before this one leaves its own values in what is not given (the body check's made the puddle 18 cm wide)
        let skin = [80.0f32, 50.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0];
        assert_eq!(lq_set_wetting(0, skin.as_ptr(), 8), LQ_OK); // the floor's profile (a mesh not marked a room: 0)
        let cam = Camera::new([0.0, 0.35, 0.0], [0.0, 0.0, 0.0], [0.0, 0.0, -1.0], if images.is_some() { 1920 } else { 256 }, if images.is_some() { 1080 } else { 256 });
        // LIQUID_PUDDLE_DEPTH: the floor's depth handed over as the game hands its depth copy (the layer's surface then
        // stands on the scene's surface, not on its columns' planes)
        let _depth = std::env::var_os("LIQUID_PUDDLE_DEPTH").map(|_| floor_depth(&mut warp, &heap, &cam));
        let mut stats = [0i32; STAT_COUNT];
        let mut ms = [0f32; MS_COUNT];
        let mut f = 0;
        let mut results = Vec::new();
        let trace = std::env::var_os("LIQUID_PUDDLE_TRACE").is_some();
        for (name, spread) in [("jet", 0.0f32), ("spray", 5.0)].into_iter().filter(|_| !trace) {
            assert_eq!(lq_clear(), LQ_OK);
            let (mut died, mut emitted) = (0, 0);
            // 30 mL in a second from 30 cm up, 1 m/s down
            for k in 0..180 {
                let mut e = [0.0f32; 16];
                if k < 60 {
                    e[0] = 1.0;
                    e[1] = 1.0;
                    e[2..5].copy_from_slice(&[0.0, 0.3, 0.0]);
                    e[5..8].copy_from_slice(&[0.0, -1.0, 0.0]);
                    e[8] = 0.03;
                    e[9] = 1.0;
                    e[10] = spread;
                }
                frame(&mut warp, &heap, &owners, records, tlas, f, if k < 60 { &e } else { &[] }, &cam);
                f += 1;
                assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
                died += stats[kks_liquid::gpu::counter::DIED];
                emitted += stats[kks_liquid::gpu::counter::EMITTED];
            }
            let p = dump(1);
            let total: f32 = p.iter().map(|q| q[4]).sum::<f32>() / 998.0;
            let (lo, hi) = p.iter().fold((f32::MAX, 0.0f32), |(a, b), q| (a.min(q[4]), b.max(q[4])));
            println!("puddle, {name}: particle mass {:.3e} .. {:.3e} kg (rho d^3 = {:.3e})", lo, hi, 998.0 * 1.5e-3f32.powi(3));
            println!("puddle, {name}: {:.1} mL in the layer, {died} died, {emitted} emitted ({:.1} mL)", total * 1e6, emitted as f32 * 3.375e-3);
            results.push(report(&format!("puddle, {name}, 2 s after"), &p, 998.0));
            if let Some(dir) = images.as_ref() {
                let mut on = settings;
                on[21] = 1.0;
                assert_eq!(lq_settings(on.as_ptr(), 23), LQ_OK);
                let lights = [0.3f32, 1.0, 0.2, 1.0, 1.0, 1.0, 1.0, 0.0, 0.0, 0.0, 0.0, 0.0];
                assert_eq!(lq_set_lights(lights.as_ptr(), 12), LQ_OK);
                frame(&mut warp, &heap, &owners, records, tlas, f, &[], &cam);
                f += 1;
                let (_, _, a, b) = read_surface(&warp);
                write_images(dir, &format!("puddle_{name}"), &cam, &a, &b, &floor_behind(cam.eye), [0.3, 1.0, 0.2], &[WATER, MILK]);
                assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
            }
        }
        // two drops of 0.3 mL set down 9 mm apart: each spreads to a puddle about 11 mm across (3.5 mm high), so they meet
        assert_eq!(lq_clear(), LQ_OK);
        for k in 0..240 {
            let mut e = Vec::new();
            if k < 6 {
                for (id, x) in [(1.0f32, -0.0045f32), (2.0, 0.0045)] {
                    let mut d = [0.0f32; 16];
                    d[0] = id;
                    d[1] = 1.0;
                    let high = std::env::var("LIQUID_PUDDLE_HEIGHT").ok().and_then(|v| v.parse::<f32>().ok()).unwrap_or(0.008);
                    d[2..5].copy_from_slice(&[x, high, 0.0]);
                    d[5..8].copy_from_slice(&[0.0, -1.0, 0.0]);
                    d[8] = 0.003;
                    d[9] = 0.2;
                    e.extend_from_slice(&d);
                }
            }
            frame(&mut warp, &heap, &owners, records, tlas, f, &e, &cam);
            f += 1;
            if trace && k < 60 {
                // where the drops' particles go: free and attached, how far from the drops' line (x) and how fast
                let p = dump(1);
                let far = |q: &[f32; kks_liquid::system::DUMP_FLOATS]| (q[2] * q[2]).sqrt().max((q[0].abs() - 0.0045).max(0.0));
                let speed = |q: &[f32; kks_liquid::system::DUMP_FLOATS]| (q[10] * q[10] + q[11] * q[11] + q[12] * q[12]).sqrt();
                for (label, state) in [("free", 1.0f32), ("attached", 2.0)] {
                    let mut d: Vec<f32> = p.iter().filter(|q| q[3] == state).map(far).collect();
                    let mut v: Vec<f32> = p.iter().filter(|q| q[3] == state).map(speed).collect();
                    d.sort_by(|a, b| a.partial_cmp(b).unwrap());
                    v.sort_by(|a, b| a.partial_cmp(b).unwrap());
                    let high = p.iter().filter(|q| q[3] == state).map(|q| q[1]).fold(0.0f32, f32::max);
                    // the liquid's own motion: velocities about their mean (a falling drop: none but its own oscillation)
                    let sel: Vec<_> = p.iter().filter(|q| q[3] == state).collect();
                    if !sel.is_empty() {
                        let n = sel.len() as f32;
                        let mean = [0usize, 1, 2].map(|c| sel.iter().map(|q| q[10 + c]).sum::<f32>() / n);
                        let rms = (sel.iter().map(|q| (0..3).map(|c| (q[10 + c] - mean[c]).powi(2)).sum::<f32>()).sum::<f32>() / n).sqrt();
                        let centre = [0usize, 1, 2].map(|c| sel.iter().map(|q| q[c]).sum::<f32>() / n);
                        let size = (sel.iter().map(|q| (0..3).map(|c| (q[c] - centre[c]).powi(2)).sum::<f32>()).sum::<f32>() / n).sqrt();
                        println!(
                            "  frame {k:2} {label:8}: mean velocity ({:6.0}, {:6.0}, {:6.0}) mm/s, about it {:5.0} mm/s rms; size {:5.1} mm rms",
                            mean[0] * 1e3,
                            mean[1] * 1e3,
                            mean[2] * 1e3,
                            rms * 1e3,
                            size * 1e3
                        );
                    }
                    if !d.is_empty() {
                        println!(
                            "  frame {k:2} {label:8}: {:4}, off the drops 50 / 90 / max {:5.1} / {:5.1} / {:5.1} mm, speed 50 / max {:5.0} / {:5.0} mm/s, highest {:4.1} mm",
                            d.len(),
                            d[d.len() / 2] * 1e3,
                            d[(d.len() - 1) * 9 / 10] * 1e3,
                            d[d.len() - 1] * 1e3,
                            v[v.len() / 2] * 1e3,
                            v[v.len() - 1] * 1e3,
                            high * 1e3
                        );
                    }
                }
            }
            if k == 20 || k == 239 {
                let p = dump(1);
                report(&format!("two drops, {} s", (k + 1) as f32 / 60.0), &p, 998.0);
            }
        }
        let p = dump(1);
        let (merged, count, _) = pieces(&p, 0.003);
        println!("two drops: {count} pieces at the end, the largest {:.0} %", merged * 100.0);
        if let Ok(path) = std::env::var("LIQUID_PUDDLE_POINTS") {
            // x, z (mm), mass (mg), H (mm), open directions: for a look at the drops
            let text: String = p.iter().map(|q| format!("{:.2} {:.2} {:.2} {:.3} {}
", q[0] * 1e3, q[2] * 1e3, q[4] * 1e6, q[5] * 1e3, q[6])).collect();
            std::fs::write(path, text).unwrap();
        }
        // LIQUID_PUDDLE_DRIP: semen (1.5 mm, a 3.9 Pa gel) dripping from 1 m onto the floor, a drop at a time: the drops land on
        // the heap the earlier ones made (4.4 m/s) and should go into it, not lie beside it as granules
        if std::env::var_os("LIQUID_PUDDLE_DRIP").is_some() {
            assert_eq!(lq_clear(), LQ_OK);
            let mut semen: [f32; 18] = [1030.0, 30.0, 0.05, 20.0, 0.8, 0.05, 0.01, 0.0, 80.0, 0.05, 0.92, 0.92, 0.86, 1.0, 0.08, 1.5, 3.9, 0.055];
            // LIQUID_DRIP_LIQUID: water (Newtonian, 1 mPa s), thick (Newtonian 30 Pa s), noyield (semen without its yield stress)
            match std::env::var("LIQUID_DRIP_LIQUID").unwrap_or_default().as_str() {
                "water" => {
                    semen[..6].copy_from_slice(&[998.0, 0.001, 0.001, 0.0, 1.0, 0.0728]);
                    semen[16] = 0.0;
                }
                "thick" => {
                    semen[1..5].copy_from_slice(&[30.0, 30.0, 0.0, 1.0]);
                    semen[16] = 0.0;
                }
                "noyield" => semen[16] = 0.0,
                // the surface check's syrup (1420 kg/m3, Newtonian 10 Pa s, 0.05 N/m)
                "syrup" => {
                    semen[..6].copy_from_slice(&[1420.0, 10.0, 10.0, 0.0, 1.0, 0.05]);
                    semen[16] = 0.0;
                }
                _ => {}
            }
            let drop_height: f32 = std::env::var("LIQUID_DRIP_HEIGHT").ok().and_then(|v| v.parse().ok()).unwrap_or(1.0);
            // LIQUID_DRIP_GAMMA: its surface tension (N/m) instead
            if let Some(g) = std::env::var("LIQUID_DRIP_GAMMA").ok().and_then(|v| v.parse::<f32>().ok()) {
                semen[5] = g;
            }
            // LIQUID_DRIP_FRAMES: the emitter on that many frames only (a single disc or two of liquid, then its own motion)
            let on_frames: i32 = std::env::var("LIQUID_DRIP_FRAMES").ok().and_then(|v| v.parse().ok()).unwrap_or(240);
            // LIQUID_DRIP_RATE (L/s), LIQUID_DRIP_SPEED (m/s), LIQUID_DRIP_DIR (x,y,z): a jet instead of the drip (the game's
            // BodyFluids: 0.089 L/s at 1.1 m/s nearly level, design section 52)
            let var = |name: &str, default: f32| std::env::var(name).ok().and_then(|v| v.parse::<f32>().ok()).unwrap_or(default);
            let (rate, speed) = (var("LIQUID_DRIP_RATE", 0.002), var("LIQUID_DRIP_SPEED", 0.05));
            let dir: Vec<f32> = std::env::var("LIQUID_DRIP_DIR").ok().map(|v| v.split(',').filter_map(|x| x.trim().parse().ok()).collect()).unwrap_or_default();
            let dir = if dir.len() == 3 { [dir[0], dir[1], dir[2]] } else { [0.0, -1.0, 0.0] };
            assert_eq!(lq_set_type(3, semen.as_ptr(), 18), LQ_OK);
            // LIQUID_DRIP_SETTINGS: settings index=value pairs (5 the solver's iterations, 6 the viscosity's, 12 the
            // constraint's relaxation, 13 the viscosity's omega), comma separated
            if let Ok(v) = std::env::var("LIQUID_DRIP_SETTINGS") {
                let mut s = settings;
                for pair in v.split(',') {
                    let mut it = pair.split('=');
                    if let (Some(i), Some(x)) = (it.next().and_then(|i| i.trim().parse::<usize>().ok()), it.next().and_then(|x| x.trim().parse::<f32>().ok())) {
                        if i < s.len() {
                            s[i] = x;
                        }
                    }
                }
                assert_eq!(lq_settings(s.as_ptr(), 23), LQ_OK);
            }
            for k in 0..360 {
                let mut e = [0.0f32; 16];
                if k < on_frames {
                    e[0] = 4.0;
                    e[1] = 3.0;
                    e[2..5].copy_from_slice(&[0.0, drop_height, 0.0]);
                    e[5..8].copy_from_slice(&dir);
                    e[8] = rate;
                    e[9] = speed;
                    e[10] = 3.0;
                }
                frame(&mut warp, &heap, &owners, records, tlas, f, if k < on_frames { &e } else { &[] }, &cam);
                f += 1;
                if on_frames < 240 && k < 30 {
                    // the liquid's own motion: velocities about its centre of mass (sideways, down), its pieces, its size
                    let p = dump(1);
                    let air: Vec<_> = p.iter().filter(|q| q[3] == 1.0).collect();
                    let m: f32 = air.iter().map(|q| q[4]).sum::<f32>().max(1e-12);
                    let c = |j: usize| air.iter().map(|q| q[4] * q[j]).sum::<f32>() / m;
                    let (vx, vy, vz) = (c(10), c(11), c(12));
                    let (x, y, z) = (c(0), c(1), c(2));
                    let n = air.len().max(1) as f32;
                    let side = (air.iter().map(|q| (q[10] - vx).powi(2) + (q[12] - vz).powi(2)).sum::<f32>() / n).sqrt();
                    let down = (air.iter().map(|q| (q[11] - vy).powi(2)).sum::<f32>() / n).sqrt();
                    let size = (air.iter().map(|q| (q[0] - x).powi(2) + (q[1] - y).powi(2) + (q[2] - z).powi(2)).sum::<f32>() / n).sqrt();
                    let owned: Vec<[f32; kks_liquid::system::DUMP_FLOATS]> = air.iter().map(|q| **q).collect();
                    let (_, count, _) = pieces(&owned, 0.003);
                    // nearest neighbours (the parcels' spacing; d = 1.5 mm)
                    let mut nn: Vec<f32> = owned
                        .iter()
                        .enumerate()
                        .map(|(i, a)| {
                            owned
                                .iter()
                                .enumerate()
                                .filter(|(j, _)| *j != i)
                                .map(|(_, b)| ((a[0] - b[0]).powi(2) + (a[1] - b[1]).powi(2) + (a[2] - b[2]).powi(2)).sqrt())
                                .fold(f32::INFINITY, f32::min)
                        })
                        .collect();
                    nn.sort_by(|a, b| a.partial_cmp(b).unwrap());
                    print!("disc {k}: nearest {:.2} / {:.2} mm (least / median); ", nn.first().copied().unwrap_or(0.0) * 1e3, nn.get(nn.len() / 2).copied().unwrap_or(0.0) * 1e3);
                    println!(
                        "disc {k}: {} free in {count} pieces, size rms {:.2} mm, its own motion sideways {:.1} mm/s, along {:.1} mm/s; centre moving ({:.1}, {:.2}, {:.1}) mm/s / m/s / mm/s",
                        air.len(),
                        size * 1e3,
                        side * 1e3,
                        down * 1e3,
                        vx * 1e3,
                        vy,
                        vz * 1e3
                    );
                }
                if std::env::var_os("LIQUID_DRIP_EARLY").is_some() && k < 8 {
                    // the first frames: the new particles' sideways motion, outward (along r) and round the axis
                    let p = dump(1);
                    let air: Vec<_> = p.iter().filter(|q| q[3] == 1.0).collect();
                    let n = air.len().max(1) as f32;
                    let (mut radial, mut round, mut rr, mut down) = (0.0f32, 0.0f32, 0.0f32, 0.0f32);
                    for q in &air {
                        let r = (q[0] * q[0] + q[2] * q[2]).sqrt().max(1e-6);
                        let (ux, uz) = (q[0] / r, q[2] / r);
                        let vr = q[10] * ux + q[12] * uz;
                        let vt = -q[10] * uz + q[12] * ux;
                        radial += vr;
                        round += vt * vt;
                        rr += r * r;
                        down += q[11];
                    }
                    let mut lat: Vec<f32> = air.iter().map(|q| (q[10] * q[10] + q[12] * q[12]).sqrt()).collect();
                    lat.sort_by(|a, b| a.partial_cmp(b).unwrap());
                    let mut ys: Vec<f32> = air.iter().map(|q| q[1]).collect();
                    ys.sort_by(|a, b| a.partial_cmp(b).unwrap());
                    println!(
                        "drip early {k}: {} free, r rms {:.2} mm, sideways median {:.0} max {:.0} mm/s, mean outward {:.0} mm/s, round the axis rms {:.0} mm/s, down {:.2} m/s, y {:.4} .. {:.4}",
                        air.len(),
                        (rr / n).sqrt() * 1e3,
                        lat.get(lat.len() / 2).copied().unwrap_or(0.0) * 1e3,
                        lat.last().copied().unwrap_or(0.0) * 1e3,
                        radial / n * 1e3,
                        (round / n).sqrt() * 1e3,
                        -down / n,
                        ys.first().copied().unwrap_or(0.0),
                        ys.last().copied().unwrap_or(0.0)
                    );
                }
                if k < 40 && k % 4 == 3 {
                    // in the air: how far off the axis, how fast sideways, by height
                    let p = dump(1);
                    for (lo, hi) in [(0.9f32, 1.01f32), (0.6, 0.9), (0.3, 0.6), (0.0, 0.3)] {
                        let air: Vec<_> = p.iter().filter(|q| q[3] == 1.0 && (lo..hi).contains(&q[1])).collect();
                        let n = air.len().max(1) as f32;
                        let off = (air.iter().map(|q| q[0] * q[0] + q[2] * q[2]).sum::<f32>() / n).sqrt();
                        let side = (air.iter().map(|q| q[10] * q[10] + q[12] * q[12]).sum::<f32>() / n).sqrt();
                        let down = air.iter().map(|q| q[11]).sum::<f32>() / n;
                        print!("[{lo:.1}-{hi:.1} m: {} free, {:.1} mm off, {:.0} mm/s sideways, {:.2} m/s down] ", air.len(), off * 1e3, side * 1e3, -down);
                    }
                    let att: Vec<_> = p.iter().filter(|q| q[3] == 2.0).collect();
                    let n = att.len().max(1) as f32;
                    println!(
                        "frame {k}: {} attached, {:.1} mm off, {:.0} mm/s",
                        att.len(),
                        (att.iter().map(|q| q[0] * q[0] + q[2] * q[2]).sum::<f32>() / n).sqrt() * 1e3,
                        (att.iter().map(|q| q[10] * q[10] + q[11] * q[11] + q[12] * q[12]).sum::<f32>() / n).sqrt() * 1e3
                    );
                }
                if std::env::var_os("LIQUID_DRIP_HEAP").is_some() && (90..100).contains(&k) {
                    // the outermost columns frame by frame: where they are, how fast they say they go
                    let p = dump(1);
                    let mut att: Vec<_> = p.iter().filter(|q| q[3] == 2.0).map(|q| ((q[0] * q[0] + q[2] * q[2]).sqrt(), (q[10] * q[0] + q[12] * q[2]) / (q[0] * q[0] + q[2] * q[2]).sqrt().max(1e-9), q[4], q[13])).collect();
                    att.sort_by(|a, b| b.0.partial_cmp(&a.0).unwrap());
                    let top: Vec<String> = att.iter().take(6).map(|t| format!("{:.3}@{:.1}", t.0 * 1e3, t.1 * 1e3)).collect();
                    println!("edge {k}: {} columns; outermost r mm @ v out mm/s: {}", att.len(), top.join(" "));
                }
                if k % 30 == 29 || (std::env::var_os("LIQUID_DRIP_HEAP").is_some() && k % 6 == 5 && k < 120) {
                    let p = dump(1);
                    let att: Vec<_> = p.iter().filter(|q| q[3] == 2.0).collect();
                    // the heap: its volume's radius (90 % of the volume within) and its height there
                    let vol: f32 = att.iter().map(|q| q[4]).sum::<f32>().max(1e-12);
                    let mut by_r: Vec<(f32, f32, f32)> = att.iter().map(|q| ((q[0] * q[0] + q[2] * q[2]).sqrt(), q[4], q[5])).collect();
                    by_r.sort_by(|a, b| a.0.partial_cmp(&b.0).unwrap());
                    let (mut acc, mut r90) = (0.0f32, 0.0f32);
                    for t in &by_r {
                        acc += t.1;
                        if acc >= 0.9 * vol {
                            r90 = t.0;
                            break;
                        }
                    }
                    let centre_h = by_r.iter().take(5).map(|t| t.2).fold(0.0f32, f32::max);
                    println!("heap {:.2} s: {} columns, 90 % of the volume within {:.1} mm, height at the centre {:.2} mm", f64::from(k + 1) / 60.0, att.len(), r90 * 1e3, centre_h * 1e3);
                    if k == 119 {
                        // its columns from the centre out: radius, mass (particles), H, the layer's acceleration and the
                        // velocity outward, open contact line directions
                        let mut cols: Vec<_> = att.iter().map(|q| **q).collect();
                        cols.sort_by(|a, b| (a[0] * a[0] + a[2] * a[2]).partial_cmp(&(b[0] * b[0] + b[2] * b[2])).unwrap());
                        let step = (cols.len() / 12).max(1);
                        for q in cols.iter().step_by(step) {
                            let r = (q[0] * q[0] + q[2] * q[2]).sqrt().max(1e-9);
                            let (ux, uz) = (q[0] / r, q[2] / r);
                            println!(
                                "  column at r {:.1} mm: mass {:.1}, H {:.2} mm, layer accel out {:.2} m/s2 (|a| {:.2}), v out {:.2} mm/s, open {}",
                                r * 1e3,
                                q[4] / (1420.0 * 0.0015f32.powi(3)),
                                q[5] * 1e3,
                                q[7] * ux + q[9] * uz,
                                (q[7] * q[7] + q[8] * q[8] + q[9] * q[9]).sqrt(),
                                (q[10] * ux + q[12] * uz) * 1e3,
                                q[6]
                            );
                        }
                    }
                    let (largest, count, _) = pieces(&p, 0.003);
                    let mut hs: Vec<f32> = att.iter().map(|q| q[5]).collect();
                    hs.sort_by(|a, b| a.partial_cmp(b).unwrap());
                    let mut rs: Vec<f32> = att.iter().map(|q| (q[0] * q[0] + q[2] * q[2]).sqrt()).collect();
                    rs.sort_by(|a, b| a.partial_cmp(b).unwrap());
                    let mut ms: Vec<f32> = att.iter().map(|q| q[4] / (1030.0 * 0.0015f32.powi(3))).collect();
                    ms.sort_by(|a, b| a.partial_cmp(b).unwrap());
                    let q = |v: &Vec<f32>, f: f32| v.get(((v.len() as f32 - 1.0) * f) as usize).copied().unwrap_or(f32::NAN);
                    println!(
                        "drip {k}: {} free, {} attached, {count} pieces (largest {:.0} %), H median {:.2} max {:.2} mm, r 50/90/max {:.1}/{:.1}/{:.1} cm, mass median {:.2} max {:.2}",
                        p.len() - att.len(),
                        att.len(),
                        largest * 100.0,
                        q(&hs, 0.5) * 1e3,
                        q(&hs, 1.0) * 1e3,
                        q(&rs, 0.5) * 100.0,
                        q(&rs, 0.9) * 100.0,
                        q(&rs, 1.0) * 100.0,
                        q(&ms, 0.5),
                        q(&ms, 1.0)
                    );
                }
            }
            let p = dump(1);
            let (largest, count, _) = pieces(&p, 0.003);
            let mut masses: Vec<f32> = p.iter().map(|q| q[4]).collect();
            masses.sort_by(|a, b| a.partial_cmp(b).unwrap());
            println!(
                "drip: {} particles ({} attached), {count} pieces, the largest {:.0} % of the volume, {:.1} mL, median mass {:.2} particles",
                p.len(),
                p.iter().filter(|q| q[3] == 2.0).count(),
                largest * 100.0,
                p.iter().map(|q| f64::from(q[4])).sum::<f64>() / 1030.0 * 1e6,
                masses.get(masses.len() / 2).copied().unwrap_or(0.0) / (1030.0 * 0.0015f32.powi(3))
            );
        }
        // LIQUID_PUDDLE_UPWARD (design section 45): semen shot straight up at 1.5 m/s from 10 cm (10 mL/s for 1 s, a facial's
        // spurt with the man not there), falling back onto the floor through the jet still rising (meeting it at about 3 m/s).
        // A viscous liquid (Oh >> 1) colliding with itself only merges: no particle flies off sideways faster than 0.5 m/s, and
        // it lands as one lump round the axis
        if std::env::var_os("LIQUID_PUDDLE_UPWARD").is_some() {
            assert_eq!(lq_clear(), LQ_OK);
            let semen: [f32; 18] = [1030.0, 30.0, 0.05, 20.0, 0.8, 0.05, 0.01, 0.0, 80.0, 0.05, 0.92, 0.92, 0.86, 1.0, 0.08, 1.5, 3.9, 0.055];
            assert_eq!(lq_set_type(3, semen.as_ptr(), 18), LQ_OK);
            let (mut fastest_side, mut fast_most) = (0.0f32, 0usize);
            for k in 0..240 {
                let mut e = [0.0f32; 16];
                e[0] = 8.0;
                e[1] = 3.0;
                e[2..5].copy_from_slice(&[0.0, 0.1, 0.0]);
                e[5..8].copy_from_slice(&[0.0, 0.99, 0.13]);
                e[8] = 0.01;
                e[9] = 1.5;
                e[15] = 1.0;
                frame(&mut warp, &heap, &owners, records, tlas, f, &e, &cam);
                f += 1;
                let p = dump(1);
                let side: Vec<f32> = p.iter().filter(|q| q[3] == 1.0).map(|q| (q[10] * q[10] + q[12] * q[12]).sqrt()).collect();
                fastest_side = side.iter().copied().fold(fastest_side, f32::max);
                fast_most = fast_most.max(side.iter().filter(|&&v| v > 0.5).count());
                if k % 6 == 0 && k < 90 {
                    // where the fast ones are: their heights, how fast they go up or down; the jet's own sideways motion
                    // (0.13 x 1.5 m/s) taken out: v - (0, 0, 0.195)
                    let fast: Vec<_> = p.iter().filter(|q| q[3] == 1.0 && (q[10] * q[10] + (q[12] - 0.195) * (q[12] - 0.195)).sqrt() > 0.3).collect();
                    let mut ys: Vec<f32> = fast.iter().map(|q| q[1]).collect();
                    ys.sort_by(|a, b| a.partial_cmp(b).unwrap());
                    let up = fast.iter().filter(|q| q[11] > 0.0).count();
                    if !fast.is_empty() {
                        println!(
                            "upward frame {k}: {} free going off the jet's line faster than 0.3 m/s, at heights {:.1} .. {:.1} cm (median {:.1}), {up} of them rising",
                            fast.len(),
                            ys[0] * 100.0,
                            ys[ys.len() - 1] * 100.0,
                            ys[ys.len() / 2] * 100.0
                        );
                    }
                }
                if k % 30 == 29 {
                    let att: Vec<_> = p.iter().filter(|q| q[3] == 2.0).collect();
                    let (largest, count, _) = pieces(&p, 0.003);
                    let mut rs: Vec<f32> = att.iter().map(|q| (q[0] * q[0] + (q[2] - 0.0).powi(2)).sqrt()).collect();
                    rs.sort_by(|a, b| a.partial_cmp(b).unwrap());
                    println!(
                        "upward {:.1} s: {} particles ({} free, {} on the floor), {count} pieces (the largest {:.0} %), on the floor within {:.1} / {:.1} cm (50 / 90 %); free sideways at most {:.0} mm/s so far, {fast_most} at once faster than 0.5 m/s",
                        f64::from(k + 1) / 60.0,
                        p.len(),
                        p.len() - att.len(),
                        att.len(),
                        largest * 100.0,
                        rs.get(rs.len() / 2).copied().unwrap_or(0.0) * 100.0,
                        rs.get(rs.len() * 9 / 10).copied().unwrap_or(0.0) * 100.0,
                        fastest_side * 1e3
                    );
                }
            }
        }
        // the volume ledger and the emitters' simulated time (design section 41): 4 mL/s of semen for 0.15 s of simulated
        // time (0.6 mL), at 2 m/s from 30 cm, at 10, 30 and 60 frames a second (at 10 the host falls behind: a frame covers
        // its most substeps, 33 ms): the same volume let out at every rate, and all of it accounted for after 3 s
        {
            let saved_fps = std::env::var("LIQUID_FPS").ok();
            let semen: [f32; 18] = [1030.0, 30.0, 0.05, 20.0, 0.8, 0.05, 0.01, 0.0, 80.0, 0.05, 0.92, 0.92, 0.86, 1.0, 0.08, 1.5, 3.9, 0.055];
            let mut emitted_at = Vec::new();
            // the films a clear leaves (the atlas is not cleared): the ledger starts with them as already let out
            let mut carried = {
                use kks_liquid::state::*;
                let mut stats = [0i32; STAT_COUNT];
                let mut ms = [0f32; MS_COUNT];
                assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
                f64::from(stats[STAT_VOL_FILM] + stats[STAT_VOL_SOAKED] + stats[STAT_VOL_RESIDUE]) * 1e-3
            };
            for fps in [10.0f64, 30.0, 60.0] {
                std::env::set_var("LIQUID_FPS", format!("{fps}"));
                assert_eq!(lq_clear(), LQ_OK);
                assert_eq!(lq_set_type(3, semen.as_ptr(), 18), LQ_OK);
                let mut e = [0.0f32; 16];
                e[0] = 9.0;
                e[1] = 3.0;
                e[2..5].copy_from_slice(&[0.0, 0.3, 0.0]);
                e[5..8].copy_from_slice(&[0.3, -1.0, 0.0]);
                e[8] = 0.004;
                e[9] = 2.0;
                e[15] = 0.15;
                let mut stats = [0i32; STAT_COUNT];
                let mut ms = [0f32; MS_COUNT];
                for g in 0..(3.0 * fps) as i32 {
                    frame(&mut warp, &heap, &owners, records, tlas, g, &e, &cam);
                    assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
                }
                use kks_liquid::state::*;
                let v = |i: usize| f64::from(stats[i]) * 1e-3; // mL
                let emitted = v(STAT_VOL_EMITTED);
                let parts = [v(STAT_VOL_PARTICLES), v(STAT_VOL_FILM), v(STAT_VOL_SOAKED), v(STAT_VOL_RESIDUE), v(STAT_VOL_EVAPORATED), v(STAT_VOL_LOST)];
                let accounted: f64 = parts.iter().sum();
                println!(
                    "ledger, {fps} frames a second: emitted {emitted:.3} mL = particles {:.3} + films {:.3} + soaked up {:.3} + residue {:.3} + evaporated {:.4} + lost {:.3} (unaccounted {:.4} mL); simulated {:.2} s",
                    parts[0],
                    parts[1],
                    parts[2],
                    parts[3],
                    parts[4],
                    parts[5],
                    emitted - accounted,
                    f64::from(stats[STAT_SIM_TICKS]) * 1e-4
                );
                assert!((emitted - carried - 0.6).abs() < 0.0035, "{fps} frames a second: {:.4} mL emitted of 0.6 (4 mL/s for 0.15 s simulated)", emitted - carried);
                assert!((emitted - accounted).abs() < 0.01 * emitted, "{fps} frames a second: {:.4} mL of {emitted:.3} unaccounted", emitted - accounted);
                emitted_at.push(emitted - carried);
                carried = parts[1] + parts[2] + parts[3];
            }
            println!("ledger: let out {emitted_at:.4?} mL at 10, 30, 60 frames a second");
            match saved_fps {
                Some(v) => std::env::set_var("LIQUID_FPS", v),
                None => std::env::remove_var("LIQUID_FPS"),
            }
            assert_eq!(lq_clear(), LQ_OK);
        }
        // a thin stream (design section 34): 10 mL/s at 3 m/s straight down from 50 cm, 3 s, of water that asks for no
        // spacing of its own (type 2: the coarse layer's). Its diameter 2 sqrt(Q / (pi U)) = 2.1 mm is under the coarse
        // spacing: it flies in the fine layer (a particle every 1.1 mm of it), and what lands goes to the coarse layer
        assert_eq!(lq_clear(), LQ_OK);
        let coarse_water: [f32; 15] = [998.0, 0.001, 0.001, 0.0, 1.0, 0.0728, 0.01, 0.0, 50.0, 0.2, 0.3, 0.6, 1.0, 0.0, 0.05];
        assert_eq!(lq_set_type(2, coarse_water.as_ptr(), 15), LQ_OK);
        let (mut handed, mut most_fine, mut gaps, mut off_axis) = (0i64, 0usize, Vec::new(), 0.0f32);
        for k in 0..300 {
            let mut e = [0.0f32; 16];
            if k < 180 {
                e[0] = 3.0;
                e[1] = 2.0;
                e[2..5].copy_from_slice(&[0.0, 0.5, 0.0]);
                e[5..8].copy_from_slice(&[0.0, -1.0, 0.0]);
                e[8] = 0.01;
                e[9] = 3.0;
            }
            // LIQUID_IMAGES: the stream from the side, 12 cm away, its surface on (thickness, normals, water's preview)
            let side = Camera::new([0.12, 0.25, 0.0], [0.0, 0.25, 0.0], [0.0, 1.0, 0.0], 1920, 1080);
            let shoot = images.is_some() && k == 120;
            if shoot {
                let mut on = settings;
                on[21] = 1.0;
                assert_eq!(lq_settings(on.as_ptr(), 23), LQ_OK);
                let lights = [0.3f32, 1.0, 0.5, 1.0, 1.0, 1.0, 1.0, 0.0, 0.0, 0.0, 0.0, 0.0];
                assert_eq!(lq_set_lights(lights.as_ptr(), 12), LQ_OK);
            }
            frame(&mut warp, &heap, &owners, records, tlas, f, if k < 180 { &e } else { &[] }, if shoot { &side } else { &cam });
            if shoot {
                let (_, _, a, b) = read_surface(&warp);
                write_images(images.as_ref().unwrap(), "stream_side", &side, &a, &b, &floor_behind(side.eye), [0.3, 1.0, 0.5], &[WATER, MILK]);
                assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
            }
            f += 1;
            assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
            handed += i64::from(stats[kks_liquid::gpu::counter::HANDED_OVER]);
            let fine = dump(1);
            most_fine = most_fine.max(fine.len());
            if k == 120 {
                // the stream in the air between 10 and 40 cm: its particles' gaps along it, how far they are off its axis
                let mut ys: Vec<f32> = fine.iter().filter(|q| q[3] == 1.0 && (0.1..0.4).contains(&q[1])).map(|q| q[1]).collect();
                ys.sort_by(|a, b| a.partial_cmp(b).unwrap());
                gaps = ys.windows(2).map(|w| w[1] - w[0]).collect();
                gaps.sort_by(|a, b| a.partial_cmp(b).unwrap());
                let air: Vec<_> = fine.iter().filter(|q| q[3] == 1.0 && (0.1..0.4).contains(&q[1])).collect();
                off_axis = (air.iter().map(|q| q[0] * q[0] + q[2] * q[2]).sum::<f32>() / air.len().max(1) as f32).sqrt();
            }
        }
        let (coarse, fine) = (dump(0), dump(1));
        let volume = |p: &[[f32; kks_liquid::system::DUMP_FLOATS]]| p.iter().map(|q| f64::from(q[4]) / 998.0).sum::<f64>();
        let (vc, vf) = (volume(&coarse), volume(&fine));
        let median_gap = gaps.get(gaps.len() / 2).copied().unwrap_or(f32::NAN);
        println!(
            "stream: in the air {} gaps, median {:.2} mm, {:.2} mm off its axis (rms); {handed} landed into the coarse layer, the fine layer at most {most_fine}; at the end {:.1} mL coarse ({} particles), {:.1} mL fine ({} particles) of 30",
            gaps.len(),
            median_gap * 1e3,
            off_axis * 1e3,
            vc * 1e6,
            coarse.len(),
            vf * 1e6,
            fine.len()
        );
        assert!(median_gap < 2e-3, "the stream's particles {:.1} mm apart", median_gap * 1e3);
        assert!(handed > 0 && vc > 4.0 * vf, "what landed stayed fine: {:.1} mL coarse, {:.1} mL fine", vc * 1e6, vf * 1e6);
        assert!(((vc + vf) * 1e6 - 30.0).abs() < 4.5, "{:.1} mL of 30 in the particles", (vc + vf) * 1e6);
        assert_eq!(lq_destroy(), LQ_OK);
        // a puddle: one piece holds most of it, about 3 mm high
        if trace {
            return;
        }
        for (share, _, _, height) in &results {
            assert!(*share > 0.7, "the largest piece holds {:.0} % of the liquid", share * 100.0);
            assert!((1.5e-3..6e-3).contains(height), "the puddle is {:.2} mm high", height * 1e3);
        }
        // each drop alone is half of it: a piece holding well over half is both (the satellites the drops' short streams
        // broke into on the way down may land apart, 1 - 11 % between runs)
        assert!(merged > 0.75, "two drops that touch stayed apart: the largest piece holds {:.0} %", merged * 100.0);
    }
}
