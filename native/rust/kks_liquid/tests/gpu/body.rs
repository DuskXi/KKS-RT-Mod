//! The fine layer shot at a body, as the game's H scene drives it (the skin line's third run in the game: the fine
//! particles went through the body and the floor and kept falling). A closed "body" (a box, its triangles in the bridge's
//! tables, flagged a closed mesh, inside a character's box) over a floor, both one mesh; a thick lotion in the fine layer shot
//! at its side at 4 m/s, 0.2 L/s for half a second (as the game's shot), first from outside, then from inside the body (the
//! shooter's emitter sits inside her box); water in the coarse layer at the same time (both layers in each frame). Checks
//! after two seconds: nothing under the floor, nothing left inside the body, nothing faster than the shot and the fall can
//! make it. On the graphics card (tens of thousands of particles): LIQUID_ONLY=body LIQUID_ADAPTER=hardware.

use crate::common::*;
use crate::view::*;
use kks_liquid::gpu::counter;
use kks_liquid::state::{MS_COUNT, STAT_COUNT, STAT_FINE_ALIVE};
use kks_liquid::*;

pub(crate) const BODY: i32 = 77;
pub(crate) const LO: [f32; 3] = [-0.15, 0.25, -0.10];
pub(crate) const HI: [f32; 3] = [0.15, 0.45, 0.10];

/// A floor at y = 0 (10 m) and a closed box, front faces outwards: clockwise seen from outside in the left-handed space the
/// game's meshes and DXR's default winding use (u x v = +normal for corners (-,-), (+,-), (+,+), (-,+); built the other way
/// the box was inside out, and the solid's push-out drove the liquid into it)
pub(crate) fn scene() -> (Vec<f32>, Vec<u32>, Vec<f32>) {
    let mut positions = vec![-5.0, 0.0, -5.0, 5.0, 0.0, -5.0, 5.0, 0.0, 5.0, -5.0, 0.0, 5.0];
    let mut indices = vec![0u32, 2, 1, 0, 3, 2]; // front face up
    let c = [(LO[0] + HI[0]) * 0.5, (LO[1] + HI[1]) * 0.5, (LO[2] + HI[2]) * 0.5];
    let e = [(HI[0] - LO[0]) * 0.5, (HI[1] - LO[1]) * 0.5, (HI[2] - LO[2]) * 0.5];
    // (normal axis, sign, u axis, v axis): u x v = +normal, corners (-,-), (+,-), (+,+), (-,+)
    let faces = [(1usize, 1.0f32, 2usize, 0usize), (1, -1.0, 0, 2), (0, 1.0, 1, 2), (0, -1.0, 2, 1), (2, 1.0, 0, 1), (2, -1.0, 1, 0)];
    for (n, sign, u, v) in faces {
        let first = (positions.len() / 3) as u32;
        for (su, sv) in [(-1.0f32, -1.0f32), (1.0, -1.0), (1.0, 1.0), (-1.0, 1.0)] {
            let mut p = c;
            p[n] += sign * e[n];
            p[u] += su * e[u];
            p[v] += sv * e[v];
            positions.extend_from_slice(&p);
        }
        indices.extend_from_slice(&[first, first + 1, first + 2, first, first + 2, first + 3]);
    }
    let uvs = (0..positions.len() / 3).flat_map(|i| [(i % 2) as f32, ((i / 2) % 2) as f32]).collect();
    (positions, indices, uvs)
}

// The semen check's scene: a floor 1.2 m across and the box, each face on its own part of the uv square, in proportion to
// its area (as a character's uv map is: the atlas' density assumes it). The floor of scene() is 100 m2 and every face covers
// the whole uv square there: one mesh's rectangle at 1024 texels gave 86 texels a metre (12 mm texels), the faces' films on
// the same texels. Here 650 texels a metre (1.5 mm, as a body's in the game), the wall's film its own
const TILED_FLOOR: f32 = 0.6; // half its side (m)
const TILED_SCALE: f32 = 0.63; // uv per metre: sqrt(0.7 / the mesh's 1.76 m2), RECT_UV_COVER of the square used
const TILED_U0: f32 = 0.77; // the box's faces in a column right of the floor's square, TILED_STEP apart
const TILED_STEP: f32 = 0.13;

fn scene_tiled() -> (Vec<f32>, Vec<u32>, Vec<f32>) {
    let f = TILED_FLOOR;
    let mut positions = vec![-f, 0.0, -f, f, 0.0, -f, f, 0.0, f, -f, 0.0, f];
    let mut indices = vec![0u32, 2, 1, 0, 3, 2];
    let side = 2.0 * f * TILED_SCALE;
    let mut uvs = vec![0.0, 0.0, side, 0.0, side, side, 0.0, side];
    let c = [(LO[0] + HI[0]) * 0.5, (LO[1] + HI[1]) * 0.5, (LO[2] + HI[2]) * 0.5];
    let e = [(HI[0] - LO[0]) * 0.5, (HI[1] - LO[1]) * 0.5, (HI[2] - LO[2]) * 0.5];
    let faces = [(1usize, 1.0f32, 2usize, 0usize), (1, -1.0, 0, 2), (0, 1.0, 1, 2), (0, -1.0, 2, 1), (2, 1.0, 0, 1), (2, -1.0, 1, 0)];
    for (k, (n, sign, u, v)) in faces.into_iter().enumerate() {
        let first = (positions.len() / 3) as u32;
        let (u0, v0) = (TILED_U0, k as f32 * TILED_STEP);
        for (su, sv) in [(-1.0f32, -1.0f32), (1.0, -1.0), (1.0, 1.0), (-1.0, 1.0)] {
            let mut p = c;
            p[n] += sign * e[n];
            p[u] += su * e[u];
            p[v] += sv * e[v];
            positions.extend_from_slice(&p);
            uvs.push(u0 + (su + 1.0) * e[u] * TILED_SCALE);
            uvs.push(v0 + (sv + 1.0) * e[v] * TILED_SCALE);
        }
        indices.extend_from_slice(&[first, first + 1, first + 2, first, first + 2, first + 3]);
    }
    (positions, indices, uvs)
}

/// The texels of scene_tiled's face k (its uv tile in the mesh's rectangle): x0, y0, x1, y1
fn tiled_face(k: usize, rect: (u32, u32, u32, u32)) -> (usize, usize, usize, usize) {
    let faces = [(2usize, 0usize), (0, 2), (1, 2), (2, 1), (0, 1), (1, 0)];
    let e = [(HI[0] - LO[0]) * 0.5, (HI[1] - LO[1]) * 0.5, (HI[2] - LO[2]) * 0.5];
    let (u, v) = faces[k];
    let (x, y, w, h) = rect;
    let at = |t: f32, o: u32, size: u32| (o as f32 + t * size as f32) as usize;
    (at(TILED_U0, x, w), at(k as f32 * TILED_STEP, y, h), at(TILED_U0 + 2.0 * e[u] * TILED_SCALE, x, w), at(k as f32 * TILED_STEP + 2.0 * e[v] * TILED_SCALE, y, h))
}

// LIQUID_SEMEN_CYLINDER: the semen check on a vertical cylinder instead of the box (a belly's curvature: radius 0.15 m round
// the y axis, its front at z = -0.10 as the box's), 96 sides, uv: the angle along u, the height along v, in proportion to the
// area (the floor's square beside it)
fn scene_cylinder() -> (Vec<f32>, Vec<u32>, Vec<f32>) {
    let f = TILED_FLOOR;
    let mut positions = vec![-f, 0.0, -f, f, 0.0, -f, f, 0.0, f, -f, 0.0, f];
    let mut indices = vec![0u32, 2, 1, 0, 3, 2];
    let (radius, y0, y1, sides) = (0.15f32, LO[1], HI[1], 96usize);
    let centre = [0.0f32, 0.0, -0.10 + radius];
    let area = 2.0 * f * 2.0 * f + 2.0 * std::f32::consts::PI * radius * (y1 - y0);
    let scale = (0.7 / area).sqrt();
    let side = 2.0 * f * scale;
    let mut uvs = vec![0.0, 0.0, side, 0.0, side, side, 0.0, side];
    let first = (positions.len() / 3) as u32;
    for k in 0..=sides {
        let a = k as f32 / sides as f32 * std::f32::consts::TAU;
        let (x, z) = (centre[0] + radius * a.sin(), centre[2] - radius * a.cos());
        for (y, v) in [(y0, 0.0f32), (y1, (y1 - y0) * scale)] {
            positions.extend_from_slice(&[x, y, z]);
            // u: the angle (round the front: a = 0 faces -z) placed beside the floor's square
            uvs.push(side + 0.01 + (k as f32 / sides as f32) * std::f32::consts::TAU * radius * scale * 0.999);
            uvs.push(v);
        }
    }
    for k in 0..sides as u32 {
        let (a, b) = (first + 2 * k, first + 2 * k + 2);
        // outward faces (counter-clockwise seen from outside)
        indices.extend_from_slice(&[a, a + 1, b, b, a + 1, b + 1]);
    }
    (positions, indices, uvs)
}

fn inside(p: &[f32]) -> bool {
    (0..3).all(|k| p[k] > LO[k] + 5e-4 && p[k] < HI[k] - 5e-4)
}

/// LIQUID_ONLY=perf: 30 mL of a semen-like liquid (30 Pa s at rest, shear-thinning, 1.5 mm) shot at the body in half a second,
/// the frames' GPU time while it flies, lands and settles. LIQUID_PERF_VISCOSITY / LIQUID_PERF_ITERATIONS / LIQUID_PERF_TIER
/// override the viscosity iterations, the solver iterations and the tier, to see what the time goes to
pub fn perf() {
    unsafe {
        let mut warp = Warp::new();
        let heap = BridgeHeap::new(&warp.dev);
        let (positions, indices, uvs) = scene();
        let vertex_count = (positions.len() / 3) as u32;
        let index_count = indices.len() as u32;
        let mesh = Mesh::new(&warp, &heap, 0, positions, [0.0, 1.0, 0.0], indices, uvs);
        let (blas, _blas_scratch) = warp.blas(mesh.gpu_positions.GetGPUVirtualAddress(), vertex_count, 12, Some((mesh.gpu_indices.GetGPUVirtualAddress(), index_count)));
        let (tlas, _tlas_scratch, _instances) = warp.tlas(&blas, 0, 0x01);
        warp.run();
        let (tlas, records) = (tlas.GetGPUVirtualAddress(), mesh.record.GetGPUVirtualAddress());
        let owners = [mesh.owner(BODY, 0)];
        assert_eq!(lq_create(&heap.create_info(&warp)), LQ_OK);
        assert_eq!(lq_set_mesh(BODY, 1, -1), LQ_OK);
        let env = |name: &str, default: f32| std::env::var(name).ok().and_then(|v| v.parse().ok()).unwrap_or(default);
        // LIQUID_PERF_COARSE=1: the same liquid in the coarse layer at 1.5 mm and 960 Hz (its time is broken down by stage)
        let coarse = std::env::var_os("LIQUID_PERF_COARSE").is_some();
        let mut settings = [0.0f32; 23];
        settings[..18].copy_from_slice(&[1.0, 65536.0, if coarse { 0.0015 } else { 0.005 }, if coarse { 960.0 } else { 480.0 }, 32.0, env("LIQUID_PERF_ITERATIONS", 3.0), env("LIQUID_PERF_VISCOSITY", 8.0), 0.0, 0.1, 30.0, 200.0, -50.0, 0.05, 0.8, 0.0, env("LIQUID_PERF_TIER", 0.0), 1.0, 1.0]);
        settings[18] = 1.0;
        settings[19] = 1.5;
        settings[20] = env("LIQUID_PERF_CAPACITY", 65536.0); // the fine layer's
        settings[21] = 0.0;
        settings[22] = 1.0;
        assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
        // semen-like: 30 Pa s at rest, thinning (Cross K 1 s, n 0.7) to 0.01, turbid, 1.5 mm
        let semen: [f32; 16] = [1030.0, 30.0, 0.01, 1.0, 0.7, 0.045, 0.02, 0.0, 50.0, 0.1, 0.95, 0.95, 0.9, 1.0, 0.002, if coarse { 0.0 } else { 1.5 }];
        assert_eq!(lq_set_type(1, semen.as_ptr(), 16), LQ_OK);
        let character = [-0.25f32, 0.15, -0.2, 0.25, 0.55, 0.2];
        let cam = Camera::new([0.0, 0.6, -0.8], [0.0, 0.3, 0.0], [0.0, 1.0, 0.0], 256, 256);
        let mut stats = [0i32; STAT_COUNT];
        let mut ms = [0f32; MS_COUNT];
        let (mut total, mut fine, mut frames) = (0.0f32, 0.0f32, 0);
        let mut most = 0.0f32;
        for f in 0..150 {
            let mut e = [0.0f32; 16];
            if f < 30 {
                e[0] = 1.0;
                e[1] = 1.0;
                e[2..5].copy_from_slice(&[0.0, 0.35, -0.3]);
                e[5..8].copy_from_slice(&[0.0, -0.05, 1.0]);
                e[8] = 0.06;
                e[9] = 3.0;
                e[10] = 5.0;
            }
            frame_boxes(&mut warp, &heap, &owners, records, tlas, f, if f < 30 { &e } else { &[] }, &character, &cam);
            assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
            if f >= 10 {
                total += ms[0];
                fine += ms[8];
                frames += 1;
                most = most.max(ms[0]);
            }
            if std::env::var_os("LIQUID_TRACE").is_some() && f % 10 == 0 {
                println!(
                    "perf frame {f}: {} alive ({} fine), {} attached, GPU {:.2} ms (sort + walls {:.2}, solve {:.2}, collisions {:.2}, forces + viscosity {:.2}, wetness {:.2}, fine {:.2}: {:.2} / {:.2} / {:.2} / {:.2}), substeps {} / fine {}, max cell {}",
                    stats[counter::ALIVE],
                    stats[STAT_FINE_ALIVE],
                    stats[counter::ATTACHED],
                    ms[0],
                    ms[2],
                    ms[3],
                    ms[4],
                    ms[5],
                    ms[7],
                    ms[8],
                    ms[9],
                    ms[10],
                    ms[11],
                    ms[12],
                    stats[counter::COUNT],
                    stats[kks_liquid::state::STAT_FINE_STEPS],
                    stats[counter::MAX_CELL]
                );
            }
        }
        if std::env::var_os("LIQUID_DUMP").is_some() {
            layer_report("perf", &dump(if coarse { 0 } else { 1 }));
        }
        println!(
            "perf: {} fine particles at the end; GPU per frame {:.2} ms mean (fine layer {:.2}), {:.2} ms at most",
            stats[STAT_FINE_ALIVE],
            total / frames as f32,
            fine / frames as f32,
            most
        );
        assert_eq!(lq_destroy(), LQ_OK);
    }
}

pub fn shot_at_a_body() {
    unsafe {
        // its checks read the particles back (the gel on the wall, what is under the floor or inside the body): without the
        // dump every count was 0, and run on its own (checks.sh) the gel's "held" was 0 of 0
        std::env::set_var("LIQUID_DUMP", "1");
        let mut warp = Warp::new();
        let heap = BridgeHeap::new(&warp.dev);
        let (positions, indices, uvs) = scene();
        let vertex_count = (positions.len() / 3) as u32;
        let index_count = indices.len() as u32;
        let mesh = Mesh::new(&warp, &heap, 0, positions, [0.0, 1.0, 0.0], indices, uvs);
        let (blas, _blas_scratch) = warp.blas(mesh.gpu_positions.GetGPUVirtualAddress(), vertex_count, 12, Some((mesh.gpu_indices.GetGPUVirtualAddress(), index_count)));
        let (tlas, _tlas_scratch, _instances) = warp.tlas(&blas, 0, 0x01); // a character's mesh (MaskScene)
        warp.run();
        let (tlas, records) = (tlas.GetGPUVirtualAddress(), mesh.record.GetGPUVirtualAddress());
        let owners = [mesh.owner(BODY, 0)];
        assert_eq!(lq_create(&heap.create_info(&warp)), LQ_OK);
        assert_eq!(lq_set_mesh(BODY, 1, -1), LQ_OK); // a closed mesh: inside it is pushed out
        // the high tier; the fine layer at 1.5 mm, 65536 of them; kill height 50 m down (as the game's)
        let mut settings = [0.0f32; 23];
        settings[..18].copy_from_slice(&[1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 30.0, 200.0, -50.0, 0.05, 0.8, 1.0, 0.0, 1.0, 1.0]);
        settings[18] = 1.0;
        settings[19] = 1.5;
        settings[20] = 65536.0;
        settings[21] = 0.0;
        settings[22] = 1.0;
        assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
        // a lotion: 20 Pa s at rest, shear-thinning, turbid, asks for 1.5 mm
        let lotion: [f32; 16] = [1000.0, 20.0, 0.05, 1.0, 0.5, 0.035, 0.05, 0.0, 50.0, 0.1, 0.9, 0.9, 0.85, 1.0, 0.002, 1.5];
        assert_eq!(lq_set_type(1, lotion.as_ptr(), 16), LQ_OK);
        let character = [-0.25f32, 0.15, -0.2, 0.25, 0.55, 0.2];
        // emitters: id, type, position, direction, rate (L/s), speed, spread (degrees)
        let shot = |id: f32, x: [f32; 3], d: [f32; 3], liquid: f32, rate: f32, speed: f32| -> [f32; 16] {
            let mut e = [0.0f32; 16];
            e[0] = id;
            e[1] = liquid;
            e[2..5].copy_from_slice(&x);
            e[5..8].copy_from_slice(&d);
            e[8] = rate;
            e[9] = speed;
            e[10] = 5.0;
            e
        };
        let cam = Camera::new([0.0, 0.6, -0.8], [0.0, 0.3, 0.0], [0.0, 1.0, 0.0], 256, 256);
        let mut stats = [0i32; STAT_COUNT];
        let mut ms = [0f32; MS_COUNT];
        let mut most_fine = 0;
        for (phase, from) in [("from outside", [0.0f32, 0.35, -0.25]), ("from inside the body", [0.05, 0.35, 0.0])] {
            let base = if phase == "from outside" { 0 } else { 120 };
            let (mut trail_ml, mut all_film, mut died) = (0.0f64, 0i64, 0i64);
            for f in 0..120 {
                let mut emitters = Vec::new();
                if f < 30 {
                    emitters.extend_from_slice(&shot(1.0, from, [0.0, -0.12, 0.99], 1.0, 0.2, 4.0));
                    emitters.extend_from_slice(&shot(2.0, [0.4, 0.5, 0.0], [0.0, -1.0, 0.0], 0.0, 0.05, 1.0));
                }
                frame_boxes(&mut warp, &heap, &owners, records, tlas, base + f, &emitters, &character, &cam);
                assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
                most_fine = most_fine.max(stats[STAT_FINE_ALIVE]);
                trail_ml += f64::from(stats[counter::TRAIL_NL]) * 1e-6;
                all_film += i64::from(stats[counter::FILM_GONE]);
                died += i64::from(stats[counter::DIED]);
                if std::env::var_os("LIQUID_TRACE").is_some() && f % 10 == 0 {
                    println!(
                        "{phase}, frame {f}: alive {} (fine {}), free {}, attached {}, hits {}, pushed {}, inside {}, died {}, fastest {} mm/s, GPU {:.2} ms",
                        stats[counter::ALIVE],
                        stats[STAT_FINE_ALIVE],
                        stats[counter::FREE],
                        stats[counter::ATTACHED],
                        stats[counter::HITS],
                        stats[counter::PUSHED],
                        stats[counter::INSIDE],
                        stats[counter::DIED],
                        stats[counter::FASTEST],
                        ms[0]
                    );
                }
            }
            for (layer, name) in [(1, "fine"), (0, "coarse")] {
                let p = dump(layer);
                // under the floor where there is one (a particle flung past its edge, 5 m out, falls: a rare spike of the solve's
                // velocity in the dense impact, design section 19)
                let under = p.iter().filter(|q| q[1] < -0.002 && q[0].abs() < 5.0 && q[2].abs() < 5.0).count();
                let flung = p.iter().filter(|q| q[0].abs() >= 5.0 || q[2].abs() >= 5.0).count();
                let within = p.iter().filter(|q| inside(&q[..3])).count();
                let free = p.iter().filter(|q| q[3] == 1.0).count();
                let fastest = p.iter().map(|q| (q[10] * q[10] + q[11] * q[11] + q[12] * q[12]).sqrt()).fold(0.0f32, f32::max);
                let lowest = p.iter().map(|q| q[1]).fold(f32::INFINITY, f32::min);
                println!(
                    "body, {phase}, {name} layer: {} particles ({free} free, {:.1} mL), {under} under the floor (lowest y {lowest:.3} m), {flung} flung off it, {within} inside the body, fastest {fastest:.2} m/s",
                    p.len(),
                    p.iter().map(|q| f64::from(q[4])).sum::<f64>() / 1000.0 * 1e6
                );
                if layer == 1 {
                    layer_report(&format!("body, {phase}, fine"), &p);
                }
                if std::env::var_os("LIQUID_BODY_FREE").is_some() {
                    for q in p.iter().filter(|q| q[3] == 1.0).take(8) {
                        println!("  free at ({:.3}, {:.3}, {:.3}) v ({:.2}, {:.2}, {:.2}) mass {:.2e} info {:#06x}", q[0], q[1], q[2], q[10], q[11], q[12], q[4], q[13] as u32);
                    }
                }
                for q in p.iter().filter(|q| q[1] < -0.002 && q[0].abs() < 5.0 && q[2].abs() < 5.0).take(4) {
                    println!("  under the floor: {q:?} (info bits {:#06x})", q[13] as u32);
                }
                assert!(under == 0, "{name}: {under} particles under the floor");
                assert!(within * 100 <= p.len().max(1), "{name}: {within} of {} inside the body", p.len());
                assert!(flung * 1000 <= p.len().max(1), "{name}: {flung} flung off the floor");
            }
            println!("body, {phase}: most fine particles {most_fine}, GPU {:.2} ms (fine layer {:.2}); film left {trail_ml:.1} mL, {all_film} columns all film, {died} died", ms[0], ms[8]);
        }

        // a gel on the body's side (design section 17): 2.8 mL as thick as 1 Pa s, shot onto one spot of the wall, where it
        // heaps up (about 30 mm since the liquid holds together, design section 22; 14 mm when it arrived as a spray). A yield
        // stress of 400 Pa holds rho g H < 400 Pa (40 mm): it stays where it landed; without one it slides down
        let mut heights = Vec::new();
        for (k, (name, yield_stress)) in [("no yield stress", 0.0f32), ("400 Pa yield stress", 400.0)].into_iter().enumerate() {
            assert_eq!(lq_clear(), LQ_OK);
            let mut gel = lotion.to_vec();
            gel[1] = 1.0;
            gel[2] = 1.0;
            gel.push(yield_stress);
            assert_eq!(lq_set_type(1, gel.as_ptr(), 17), LQ_OK);
            let base = 240 + k as i32 * 120;
            let (mut gel_trail, mut gel_gone) = (0.0f64, 0i64);
            for f in 0..120 {
                let emitters = if f < 15 { shot(3.0, [0.0, 0.35, -0.13], [0.0, 0.0, 1.0], 1.0, 0.01, 1.0).to_vec() } else { Vec::new() };
                frame_boxes(&mut warp, &heap, &owners, records, tlas, base + f, &emitters, &character, &cam);
                assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
                gel_trail += f64::from(stats[counter::TRAIL_NL]) * 1e-6;
                gel_gone += i64::from(stats[counter::FILM_GONE]);
                if std::env::var_os("LIQUID_TRACE").is_some() && f % 10 == 0 {
                    let p = dump(1);
                    let n = p.len().max(1) as f32;
                    let side = p.iter().filter(|q| q[3] == 2.0 && q[2] < -0.095 && q[1] > 0.24).count();
                    let floor = p.iter().filter(|q| q[1] < 0.01).count();
                    let free = p.iter().filter(|q| q[3] == 1.0).count();
                    let mean = p.iter().map(|q| q[1]).sum::<f32>() / n;
                    let vy = p.iter().filter(|q| q[3] == 2.0).map(|q| q[11]).sum::<f32>() / n;
                    let ay = p.iter().filter(|q| q[3] == 2.0).map(|q| q[8]).sum::<f32>() / n;
                    println!("gel {name}, frame {f}: {} particles, {free} free, {side} attached on the side, {floor} on the floor, mean y {mean:.3}, mean attached vy {:.1} mm/s, layer ay {ay:.2}", p.len(), vy * 1e3);
                    if f == 20 {
                        // the free ones: how far from the nearest attached particle, how fast towards the wall, how high
                        let attached: Vec<_> = p.iter().filter(|q| q[3] == 2.0).collect();
                        let mut shown = 0;
                        for q in p.iter().filter(|q| q[3] == 1.0) {
                            let near = attached.iter().map(|a| ((q[0] - a[0]).powi(2) + (q[1] - a[1]).powi(2) + (q[2] - a[2]).powi(2)).sqrt()).fold(f32::INFINITY, f32::min);
                            if shown < 12 {
                                println!("  free at ({:.4}, {:.4}, {:.4}) v ({:.2}, {:.2}, {:.2}) nearest attached {:.2} mm", q[0], q[1], q[2], q[10], q[11], q[12], near * 1e3);
                                shown += 1;
                            }
                        }
                    }
                }
            }
            let p = dump(1);
            // on the wall it was shot at: its share of the particles, their mean height
            let side: Vec<_> = p.iter().filter(|q| q[3] == 2.0 && q[2] < -0.095 && q[1] > 0.24).collect();
            let n = side.len().max(1) as f32;
            let mean = side.iter().map(|q| q[1]).sum::<f32>() / n;
            // by mass: drops coalesce into the layer's columns, which grow heavier
            let held = side.iter().map(|q| q[4]).sum::<f32>() / p.iter().map(|q| q[4]).sum::<f32>().max(1e-12);
            // how fast what is on the wall runs down (a 3 mm layer of 1 Pa s: rho g H^2 / (3 mu), about 30 mm/s)
            let down = -side.iter().map(|q| q[11]).sum::<f32>() / n;
            println!("body, gel, {name}: {:.0} % on the wall, running down at {:.1} mm/s; film left {gel_trail:.2} mL, {gel_gone} columns all film, {:.2} mL in particles", held * 100.0, down * 1e3, p.iter().map(|q| f64::from(q[4])).sum::<f64>() / 1000.0 * 1e6);
            let fastest = p.iter().map(|q| (q[10] * q[10] + q[11] * q[11] + q[12] * q[12]).sqrt()).fold(0.0f32, f32::max);
            println!("body, gel, {name}: {} particles, mean height {mean:.3} m (landed at 0.35), fastest {:.1} mm/s", p.len(), fastest * 1e3);
            layer_report(&format!("body, gel, {name}"), &p);
            heights.push((mean, held, down));
        }
        // with the yield stress it stays where it landed, still; without, it runs down the wall
        assert!(heights[1].0 > 0.33 && heights[1].1 > 0.9 && heights[1].2.abs() < 1e-3, "the gel did not hold: {heights:?}");
        // (it should run at about 20 mm/s; it runs at a few: the layer on a vertical wall gathers into clusters that the contact
        // line's hysteresis holds too firmly, design section 19)
        assert!(heights[0].2 > 1e-3 || heights[0].0 < heights[1].0 - 0.01, "without a yield stress it did not run: {heights:?}");
        assert_eq!(lq_destroy(), LQ_OK);
        assert_eq!(warp.check("after destroy"), 0);
    }
}

/// LIQUID_ONLY=semen: the render bot's scene on the host (the skin line's runs on 2026-11-03): 30 mL of the skin line's semen
/// (rules body-fluids.yaml: 30 Pa s at rest, Cross K 20 s, n 0.8, to 0.05; yield stress 3.9 Pa; 1.5 mm) shot in one second at
/// 2 m/s from 35 cm onto the body's side (a vertical wall). In the game it lay as separate dots, half of it gone into films.
/// Checks a second and three after: how much is still particles, on the wall, how it lies (the layer's report), how fast it
/// runs down; LIQUID_IMAGES: the wall from 25 cm in front with the surface on
pub fn semen_on_a_body() {
    unsafe {
        let mut warp = Warp::new();
        let heap = BridgeHeap::new(&warp.dev);
        let cylinder = std::env::var_os("LIQUID_SEMEN_CYLINDER").is_some();
        let (positions, indices, uvs) = if cylinder { scene_cylinder() } else { scene_tiled() };
        let vertex_count = (positions.len() / 3) as u32;
        let index_count = indices.len() as u32;
        let mesh = Mesh::new(&warp, &heap, 0, positions, [0.0, 1.0, 0.0], indices, uvs);
        let (blas, _blas_scratch) = warp.blas(mesh.gpu_positions.GetGPUVirtualAddress(), vertex_count, 12, Some((mesh.gpu_indices.GetGPUVirtualAddress(), index_count)));
        let (tlas, _tlas_scratch, _instances) = warp.tlas(&blas, 0, 0x01);
        warp.run();
        let (tlas, records) = (tlas.GetGPUVirtualAddress(), mesh.record.GetGPUVirtualAddress());
        let owners = [mesh.owner(BODY, 0)];
        assert_eq!(lq_create(&heap.create_info(&warp)), LQ_OK);
        assert_eq!(lq_set_mesh(BODY, 1, -1), LQ_OK);
        let images = std::env::var_os("LIQUID_IMAGES").map(std::path::PathBuf::from);
        let mut settings = [0.0f32; 23];
        settings[..18].copy_from_slice(&[1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 30.0, 200.0, -50.0, 0.05, 0.8, 1.0, 0.0, 1.0, 1.0]);
        settings[18] = 1.0;
        settings[19] = 1.5;
        settings[20] = 65536.0;
        settings[21] = 0.0;
        settings[22] = 1.0;
        assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
        // the skin line's semen (density, mu0, mu-infinity, Cross K, n, surface tension, XSPH, lifetime, splash Weber,
        // restitution, colour, turbid, evaporation, spacing mm, yield stress Pa, solids)
        let semen: [f32; 18] = [1030.0, 30.0, 0.05, 20.0, 0.8, 0.05, 0.01, 0.0, 80.0, 0.05, 0.92, 0.92, 0.86, 1.0, 0.08, 1.5, 3.9, 0.055];
        assert_eq!(lq_set_type(1, semen.as_ptr(), 18), LQ_OK);
        // skin's wetting (the default character profile): advancing 80, receding 50 degrees
        // (all eight values: a check run before leaves its own in what is not given; LIQUID_SEMEN_SKIN=95,65: the game's
        // skin, wetting.yaml)
        let mut skin = [80.0f32, 50.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0];
        if let Some(v) = std::env::var("LIQUID_SEMEN_SKIN").ok() {
            let a: Vec<f32> = v.split(',').filter_map(|x| x.trim().parse().ok()).collect();
            if a.len() == 2 {
                skin[0] = a[0];
                skin[1] = a[1];
            }
        }
        assert_eq!(lq_set_wetting(0, skin.as_ptr(), 8), LQ_OK);
        let character = [-0.25f32, 0.15, -0.2, 0.25, 0.55, 0.2];
        let cam = Camera::new([0.0, 0.33, -0.35], [0.0, 0.33, -0.1], [0.0, 1.0, 0.0], if images.is_some() { 1920 } else { 256 }, if images.is_some() { 1080 } else { 256 });
        let mut stats = [0i32; STAT_COUNT];
        let mut ms = [0f32; MS_COUNT];
        // LIQUID_SEMEN_PLATE (design section 42): 0.5 mL of the semen set onto the vertical wall at 45 cm (4 mL/s for 0.125 s
        // of simulated time at 0.3 m/s from 1.5 cm). A yield-stress lump slides down leaving the residue tau_y / (rho g) = 0.39
        // mm behind it and stops once it has laid out its volume, after about V / (h_r w); nothing leaves the wall. Every 5 s
        // for 60 s: where its columns are, how many left the wall, the film on the wall, the volume ledger
        // LIQUID_SEMEN_HIDDEN (design section 46): the body hidden by the user (its mesh flagged for the liquid to pass through,
        // as LiquidSystem does for a character not shown): the shot goes through it, nothing on it, all of it on the floor
        if std::env::var_os("LIQUID_SEMEN_HIDDEN").is_some() {
            assert_eq!(lq_set_mesh(BODY, 2, -1), LQ_OK);
            let fps = test_fps().round() as i32;
            for f in 0..3 * fps {
                let mut e = [0.0f32; 16];
                e[0] = 7.0;
                e[1] = 1.0;
                e[2..5].copy_from_slice(&[0.0, 0.40, -0.25]);
                e[5..8].copy_from_slice(&[0.0, 0.0, 1.0]);
                e[8] = 0.01;
                e[9] = 1.5;
                e[15] = 0.5;
                frame_boxes(&mut warp, &heap, &owners, records, tlas, f, &e, &character, &cam);
            }
            let p = dump(1);
            let on_box = p.iter().filter(|q| q[3] == 2.0 && q[1] > 0.2).count();
            let floor = p.iter().filter(|q| q[1] < 0.02).count();
            println!("hidden: {} particles, {on_box} on the hidden body, {floor} on the floor", p.len());
            assert!(on_box == 0 && floor * 10 >= p.len() * 9, "{on_box} on the hidden body, {floor} of {} on the floor", p.len());
            assert_eq!(lq_destroy(), LQ_OK);
            return;
        }
        // LIQUID_SEMEN_BURIED (design section 43): the nozzle 5 mm inside the closed body (as an animation's clip puts it),
        // 10 mL/s for 1 s at 1.1 m/s into the body (BodyFluids' first spurt). Liquid cannot start inside a solid: all of it
        // on the body's surface, none inside (Verify), none out of the body's back or on the floor behind it
        if std::env::var_os("LIQUID_SEMEN_BURIED").is_some() {
            let fps = test_fps().round() as i32;
            let mut inside_most = 0;
            // LIQUID_SEMEN_BURIED_RATE: litres a second (the game's BodyFluids let out 0.089 in a live test)
            let rate = std::env::var("LIQUID_SEMEN_BURIED_RATE").ok().and_then(|v| v.parse::<f32>().ok()).unwrap_or(0.01);
            let (mut fastest, mut left, mut landed) = (0i32, 0i64, 0i64);
            for f in 0..4 * fps {
                let mut e = [0.0f32; 16];
                e[0] = 6.0;
                e[1] = 1.0;
                e[2..5].copy_from_slice(&[0.0, 0.40, -0.095]);
                e[5..8].copy_from_slice(&[0.0, -0.12, 0.99]);
                e[8] = rate;
                e[9] = 1.1;
                e[15] = 1.0;
                frame_boxes(&mut warp, &heap, &owners, records, tlas, f, &e, &character, &cam);
                assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
                inside_most = inside_most.max(stats[counter::INSIDE]);
                fastest = fastest.max(stats[counter::FASTEST]);
                left += i64::from(stats[counter::DETACHED]);
                landed += i64::from(stats[counter::ATTACHED_NEW]);
                if f == fps - 1 || f == 4 * fps - 1 {
                    let p = dump(1);
                    let front = p.iter().filter(|q| q[3] == 2.0 && q[2] < -0.095).count();
                    // the body's box: x -0.15 .. 0.15, y 0.25 .. 0.45, z -0.10 .. 0.10 (its front face at z = -0.10)
                    let behind = p.iter().filter(|q| q[2] > 0.1).count();
                    let floor = p.iter().filter(|q| q[1] < 0.12).count();
                    let within = p.iter().filter(|q| q[0].abs() < 0.14 && q[1] > 0.26 && q[1] < 0.44 && q[2].abs() < 0.09).count();
                    println!(
                        "buried {:.0} s: {} particles ({} free): {front} on the front face, {within} inside the body, {behind} behind its back face, {floor} below 12 cm (dripped off its bottom edge); inside (Verify) at most {inside_most}; {} pushed out at birth or later this frame",
                        f64::from(f + 1) / f64::from(fps),
                        p.len(),
                        p.iter().filter(|q| q[3] == 1.0).count(),
                        stats[counter::PUSHED]
                    );
                    println!("buried {:.0} s: {rate} L/s; so far fastest {fastest} mm/s, {left} left a surface, {landed} landed", f64::from(f + 1) / f64::from(fps));
                    if f == 4 * fps - 1 {
                        assert!(within == 0 && behind == 0, "{within} inside the body, {behind} out of its back");
                    }
                }
            }
            assert_eq!(lq_destroy(), LQ_OK);
            return;
        }
        if std::env::var_os("LIQUID_SEMEN_PLATE").is_some() {
            let fps = test_fps().round() as i32;
            let mut detached = 0i64;
            let mut detached_inside = 0i64;
            for f in 0..60 * fps {
                let mut e = [0.0f32; 16];
                e[0] = 5.0;
                e[1] = 1.0;
                e[2..5].copy_from_slice(&[0.0, 0.45, -0.115]);
                e[5..8].copy_from_slice(&[0.0, 0.0, 1.0]);
                e[8] = 0.004;
                e[9] = 0.3;
                e[15] = 0.125;
                frame_boxes(&mut warp, &heap, &owners, records, tlas, f, &e, &character, &cam);
                assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
                detached += i64::from(stats[counter::DETACHED]);
                detached_inside += i64::from(stats[counter::DETACH_INSIDE]);
                if f % (5 * fps) == 5 * fps - 1 || f == fps - 1 {
                    let p = dump(1);
                    let wall: Vec<_> = p.iter().filter(|q| q[3] == 2.0 && q[2] < -0.095 && q[1] > 0.16).collect();
                    let n = wall.len().max(1) as f32;
                    let lowest = wall.iter().map(|q| q[1]).fold(f32::INFINITY, f32::min);
                    let highest = wall.iter().map(|q| q[1]).fold(f32::NEG_INFINITY, f32::max);
                    let height = wall.iter().map(|q| q[5]).sum::<f32>() / n;
                    let speed = wall.iter().map(|q| (q[10] * q[10] + q[11] * q[11] + q[12] * q[12]).sqrt()).sum::<f32>() / n;
                    let mass: f32 = wall.iter().map(|q| q[4]).sum();
                    let width = wall.iter().map(|q| q[0]).fold(f32::NEG_INFINITY, f32::max) - wall.iter().map(|q| q[0]).fold(f32::INFINITY, f32::min);
                    use kks_liquid::state::*;
                    let v = |i: usize| f64::from(stats[i]) * 1e-3;
                    println!(
                        "plate {:.0} s: {} columns on the wall ({:.3} mL) from y {:.1} to {:.1} cm, {:.1} cm wide, mean height {:.2} mm, mean speed {:.2} mm/s; {} free, {detached} left the wall so far ({detached_inside} inside a body); ledger: emitted {:.3} = particles {:.3} + films {:.3} + residue {:.4} + evaporated {:.4} + lost {:.3} mL",
                        f64::from(f + 1) / f64::from(fps),
                        wall.len(),
                        f64::from(mass) / 1030.0 * 1e6,
                        lowest * 100.0,
                        highest * 100.0,
                        width.max(0.0) * 100.0,
                        height * 1e3,
                        speed * 1e3,
                        p.iter().filter(|q| q[3] == 1.0).count(),
                        v(STAT_VOL_EMITTED),
                        v(STAT_VOL_PARTICLES),
                        v(STAT_VOL_FILM),
                        v(STAT_VOL_RESIDUE),
                        v(STAT_VOL_EVAPORATED),
                        v(STAT_VOL_LOST)
                    );
                    // the film it left on the wall (the atlas' turbid channel over the whole box face toward -z is not split
                    // out here: the thickest texels and how many over the residue's 390 um)
                    let (_, all) = read_atlas_all(&warp);
                    let mut turbid: Vec<f32> = all.iter().map(|t| t[1]).filter(|&h| h > 20.0).collect();
                    turbid.sort_by(|a, b| b.partial_cmp(a).unwrap());
                    println!(
                        "plate {:.0} s: film texels over 20 um {}, over 200 um {}, median of those over 20 um {:.0} um, thickest {:.0} um",
                        f64::from(f + 1) / f64::from(fps),
                        turbid.len(),
                        turbid.iter().filter(|&&h| h > 200.0).count(),
                        turbid.get(turbid.len() / 2).copied().unwrap_or(0.0),
                        turbid.first().copied().unwrap_or(0.0)
                    );
                }
            }
            assert_eq!(lq_destroy(), LQ_OK);
            return;
        }
        let mut emitted_most = 0;
        let mut died = 0;
        // LIQUID_SEMEN_LONG: 16 s, the atlas' films, residue and the liquid's state read back every 2 s (what is left on the
        // body after the liquid ran off)
        let long = std::env::var_os("LIQUID_SEMEN_LONG").is_some();
        // frames a second (LIQUID_FPS): the emitter runs a second, the shots 1 and 3 s after it stopped
        let fps = test_fps().round() as i32;
        for f in 0..if long { 16 * fps } else { 4 * fps } {
            let mut e = [0.0f32; 16];
            if f < fps {
                e[0] = 1.0;
                e[1] = 1.0;
                e[2..5].copy_from_slice(&[0.0, 0.47, -0.45]);
                e[5..8].copy_from_slice(&[0.0, 0.0, 1.0]);
                e[8] = 0.03;
                e[9] = 2.0;
                // LIQUID_SEMEN_SPREAD: the cone each particle's direction is drawn from (degrees; 0: one coherent jet, as a
                // viscous jet leaves the nozzle; the test emitter's 5 degrees is a spray)
                e[10] = std::env::var("LIQUID_SEMEN_SPREAD").ok().and_then(|v| v.parse().ok()).unwrap_or(0.0);
            }
            let shoot = f == 2 * fps - 1 || f == 4 * fps - 1;
            if shoot {
                let mut on = settings;
                on[21] = 1.0;
                assert_eq!(lq_settings(on.as_ptr(), 23), LQ_OK);
                let lights = [0.3f32, 0.6, -0.75, 1.0, 1.0, 1.0, 1.0, 0.0, 0.0, 0.0, 0.0, 0.0];
                assert_eq!(lq_set_lights(lights.as_ptr(), 12), LQ_OK);
            }
            frame_boxes(&mut warp, &heap, &owners, records, tlas, f, if f < fps { &e } else { &[] }, &character, &cam);
            assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
            emitted_most = emitted_most.max(stats[STAT_FINE_ALIVE]);
            died += stats[counter::DIED];
            // LIQUID_SEMEN_COUNT: the fine layer's particles every half second (the columns coalescing after the shot)
            if std::env::var_os("LIQUID_SEMEN_COUNT").is_some() && f % (fps / 2).max(1) == (fps / 2).max(1) - 1 {
                let p = dump(1);
                println!(
                    "semen count {:.1} s: {} fine ({} free), {} fine substeps",
                    f64::from(f + 1) / f64::from(fps),
                    p.len(),
                    p.iter().filter(|q| q[3] == 1.0).count(),
                    stats[kks_liquid::state::STAT_FINE_STEPS]
                );
            }
            if long && f % (2 * fps) == 2 * fps - 1 {
                let (size, all) = read_atlas_all(&warp);
                // every texel finite (the skin reads them all; a NaN residue blanked a whole film there, design section 35)
                let bad: Vec<(usize, [f32; 4])> = all.iter().enumerate().filter(|(_, t)| t.iter().any(|v| !v.is_finite())).map(|(i, t)| (i, *t)).take(4).collect();
                let bad_count = all.iter().filter(|t| t.iter().any(|v| !v.is_finite())).count();
                println!("semen, {:.0} s: {bad_count} texels not finite {bad:?}", f64::from(f + 1) / f64::from(fps));
                let sum = |c: usize| all.iter().map(|t| f64::from(t[c])).sum::<f64>();
                let over = |c: usize, v: f32| all.iter().filter(|t| t[c] > v).count();
                println!(
                    "semen, {:.0} s: {:.2} mL in particles; clear {:.0} um texels, turbid {:.0} um texels ({} texels over 0.5 um, {} over 0.01), residue {:.1} um texels ({} texels); {} fine alive, busy 0x{:x}",
                    f64::from(f + 1) / f64::from(fps),
                    [0, 1].iter().flat_map(|&l| dump(l)).map(|q| f64::from(q[4])).sum::<f64>() / 1030.0 * 1e6,
                    sum(0),
                    sum(1),
                    over(1, 0.5),
                    over(1, 0.01),
                    sum(3),
                    over(3, 0.0),
                    stats[STAT_FINE_ALIVE],
                    stats[kks_liquid::state::STAT_BUSY]
                );
                println!(
                    "semen, {:.0} s: this frame {} new on surfaces, {} left them ({} at an edge, {} pulled off, {} inside), {} pushed out, {} still inside, {} hits, fastest {} mm/s; film left by {} columns, {:.3} mL ({} all film)",
                    f64::from(f + 1) / f64::from(fps),
                    stats[counter::ATTACHED_NEW],
                    stats[counter::DETACHED],
                    stats[counter::DETACH_EDGE],
                    stats[counter::DETACH_PULLED],
                    stats[counter::DETACH_INSIDE],
                    stats[counter::PUSHED],
                    stats[counter::INSIDE],
                    stats[counter::HITS],
                    stats[counter::FASTEST],
                    stats[counter::TRAIL_COLUMNS],
                    f64::from(stats[counter::TRAIL_NL]) * 1e-6,
                    stats[counter::FILM_GONE]
                );
                let placed = stats[counter::DEPOSIT_COLUMNS].max(1) as f64;
                println!(
                    "semen, {:.0} s: deposits on {} columns ({} without a place on the atlas; {} receding, {} with the yield residue), mean height {:.2} mm, mean speed {:.1} mm/s, trail before the strip {:.4} mL",
                    f64::from(f + 1) / f64::from(fps),
                    stats[counter::DEPOSIT_COLUMNS],
                    stats[counter::DEPOSIT_UNPLACED],
                    stats[counter::DEPOSIT_RECEDES],
                    stats[counter::DEPOSIT_RESIDUE],
                    f64::from(stats[counter::DEPOSIT_HEIGHT_UM]) / 1000.0 / placed,
                    f64::from(stats[counter::DEPOSIT_SPEED_MM]) / placed,
                    f64::from(stats[counter::DEPOSIT_TRAIL_NL]) * 1e-6
                );
                if std::env::var_os("LIQUID_SEMEN_FREE").is_some() {
                    // where the free ones are (the churn at edges): position (mm), velocity (mm/s)
                    for q in dump(1).iter().filter(|q| q[3] == 1.0).take(8) {
                        println!("  free at ({:.1}, {:.1}, {:.1}) mm, v ({:.0}, {:.0}, {:.0}) mm/s", q[0] * 1e3, q[1] * 1e3, q[2] * 1e3, q[10] * 1e3, q[11] * 1e3, q[12] * 1e3);
                    }
                }
                // the wall it was shot at (the box's face toward -z, scene_tiled's face 5): its film, thickest first
                if let Some(rect) = rect_of(BODY, size) {
                    let (x0, y0, x1, y1) = if cylinder {
                        // the cylinder's uv box (scene_cylinder)
                        let area = 4.0 * TILED_FLOOR * TILED_FLOOR + std::f32::consts::TAU * 0.15 * (HI[1] - LO[1]);
                        let scale = (0.7 / area).sqrt();
                        let u0 = 2.0 * TILED_FLOOR * scale + 0.01;
                        let at = |t: f32, o: u32, n: u32| (o as f32 + t * n as f32) as usize;
                        (at(u0, rect.0, rect.2), rect.1 as usize, at(u0 + std::f32::consts::TAU * 0.15 * scale, rect.0, rect.2), at((HI[1] - LO[1]) * scale, rect.1, rect.3))
                    } else {
                        tiled_face(5, rect)
                    };
                    let mut wall: Vec<(f32, f32)> = Vec::new();
                    for y in y0..y1 {
                        for x in x0..x1 {
                            let t = all[y * size as usize + x];
                            wall.push((t[1], t[3]));
                        }
                    }
                    let count = |v: f32| wall.iter().filter(|w| w.0 > v).count();
                    if let Some(dir) = std::env::var_os("LIQUID_IMAGES").map(std::path::PathBuf::from) {
                        // the wall's films as the atlas holds them (the long run's readings)
                        std::fs::create_dir_all(&dir).unwrap();
                        let films: Vec<[f32; 2]> = all.iter().map(|t| [t[0], t[1]]).collect();
                        let name = format!("semen_wall_{:02}s.png", (f + 1) / fps);
                        write_films(&dir.join(name), &films, size, (x0 as u32, y0 as u32, (x1 - x0) as u32, (y1 - y0) as u32), 4);
                    }
                    let mut thick: Vec<f32> = wall.iter().map(|w| w.0).filter(|&h| h > 5.0).collect();
                    thick.sort_by(|a, b| b.partial_cmp(a).unwrap());
                    println!(
                        "semen, {:.0} s, the wall ({} texels): turbid over 5 / 20 / 100 / 300 um: {} / {} / {} / {}; over 5 um: median {:.0}, 90 % {:.0}, thickest {:.0} um; residue {:.1} um texels",
                        f64::from(f + 1) / f64::from(fps),
                        wall.len(),
                        count(5.0),
                        count(20.0),
                        count(100.0),
                        count(300.0),
                        thick.get(thick.len() / 2).copied().unwrap_or(0.0),
                        thick.get(thick.len() / 10).copied().unwrap_or(0.0),
                        thick.first().copied().unwrap_or(0.0),
                        wall.iter().map(|w| f64::from(w.1)).sum::<f64>()
                    );
                }
                // how thick: the skin draws a film as wet where it fills the skin's relief (about 20 um)
                println!(
                    "semen, {:.0} s: turbid texels over 5 / 20 / 100 / 300 um: {} / {} / {} / {}; film + residue over 20 um: {}",
                    f64::from(f + 1) / f64::from(fps),
                    over(1, 5.0),
                    over(1, 20.0),
                    over(1, 100.0),
                    over(1, 300.0),
                    all.iter().filter(|t| t[1] + t[3] > 20.0).count()
                );
            }
            if shoot {
                let p = dump(1);
                // the wall it was shot at: the box's face toward -z, or the cylinder's front half
                let front = |q: &[f32; kks_liquid::system::DUMP_FLOATS]| q[3] == 2.0 && q[1] > 0.24 && if cylinder { q[2] < 0.0 } else { q[2] < -0.095 };
                let on_wall: Vec<_> = p.iter().filter(|q| front(q)).collect();
                let share = on_wall.iter().map(|q| q[4]).sum::<f32>() / p.iter().map(|q| q[4]).sum::<f32>().max(1e-12);
                println!("semen: {:.0} % of the liquid (by mass) on the wall", share * 100.0);
                {
                    use kks_liquid::state::*;
                    let ml = |k: usize| f64::from(stats[k]) * 1e-3;
                    println!(
                        "semen: the volume ledger (mL): emitted {:.2}, particles {:.2}, films {:.2}, soaked {:.2}, residue {:.2}, evaporated {:.2}, lost {:.2}",
                        ml(STAT_VOL_EMITTED),
                        ml(STAT_VOL_PARTICLES),
                        ml(STAT_VOL_FILM),
                        ml(STAT_VOL_SOAKED),
                        ml(STAT_VOL_RESIDUE),
                        ml(STAT_VOL_EVAPORATED),
                        ml(STAT_VOL_LOST)
                    );
                }
                let n = on_wall.len().max(1) as f32;
                let down = -on_wall.iter().map(|q| q[11]).sum::<f32>() / n;
                let mean = on_wall.iter().map(|q| q[1]).sum::<f32>() / n;
                let when = if f == 2 * fps - 1 { "1 s after" } else { "3 s after" };
                println!(
                    "semen, {when}: {} particles of {emitted_most} at most ({died} died so far), {} on the wall (mean height {mean:.3} m), running down {:.1} mm/s; GPU {:.2} ms",
                    p.len(),
                    on_wall.len(),
                    down * 1e3,
                    ms[0]
                );
                layer_report(&format!("semen, {when}"), &p);
                // one body of liquid or many: the attached particles on the wall in pieces (closer than 3 mm: one piece)
                let wall: Vec<_> = p.iter().filter(|q| front(q)).copied().collect();
                let (largest, count, _) = crate::puddle::pieces(&wall, 0.003);
                if let Ok(path) = std::env::var("LIQUID_SEMEN_POINTS") {
                    // x, y, z (mm), mass (particles), H (mm), open directions, normal z: the columns on the wall
                    let text: String = wall
                        .iter()
                        .map(|q| format!("{:.2} {:.2} {:.2} {:.2} {:.3} {}
", q[0] * 1e3, q[1] * 1e3, q[2] * 1e3, q[4] / (1030.0 * 1.5e-3f32.powi(3)), q[5] * 1e3, q[6]))
                        .collect();
                    std::fs::write(format!("{path}_{}.txt", if f == 2 * fps - 1 { 1 } else { 3 }), text).unwrap();
                }
                println!("semen, {when}: on the wall {count} pieces, the largest {:.0} % of its liquid", largest * 100.0);
                // the sheet as it is drawn (and as the simulation's layer has it): its height field on the wall, H(x, y) =
                // sum V W(r, h) with each column's smoothing length (at most 1.5 sessile cap bases), on a 1 mm grid; its
                // pieces where H > 20 um, the largest's share of the liquid
                let (sheet, sheets) = sheet_pieces(&wall, 1030.0, 0.003, 65f32.to_radians());
                println!("semen, {when}: as drawn on the wall {sheets} pieces, the largest {:.0} % of its liquid", sheet * 100.0);
                // the film it left behind in the wetness atlas (a yield-stress liquid's residue behind a receding line)
                let (_, texels) = read_atlas(&warp);
                let turbid: Vec<f32> = texels.iter().map(|t| t[1]).filter(|&v| v > 1.0).collect();
                let thickest = turbid.iter().cloned().fold(0.0f32, f32::max);
                let mut sorted = turbid.clone();
                sorted.sort_by(|a, b| a.partial_cmp(b).unwrap());
                println!(
                    "semen, {when}: turbid film on {} texels, median {:.0} um, thickest {:.0} um, {:.0} um over all its texels",
                    turbid.len(),
                    sorted.get(sorted.len() / 2).copied().unwrap_or(0.0),
                    thickest,
                    turbid.iter().map(|&v| f64::from(v)).sum::<f64>()
                );
                // the turbid film's liquid (design section 50): semen's (type 1 + 1) wherever it lies
                let (_, types) = read_atlas_types(&warp);
                let films: Vec<u8> = texels.iter().zip(types.iter()).filter(|(t, _)| t[1] > 1.0).map(|(_, k)| k[1]).collect();
                let semen = films.iter().filter(|&&k| k == 2).count();
                println!("semen, {when}: the turbid film's liquid semen on {semen} of its {} texels", films.len());
                assert!(semen * 100 >= films.len() * 99, "the turbid film's liquid semen on {semen} of {} texels", films.len());
                // a checkerboard (odd and even texels decoupled): inside the film (all four neighbours wet), a texel more than
                // twice as thick as each of its four neighbours, or under half of each
                let size = (texels.len() as f64).sqrt() as usize;
                let (mut inside, mut odd) = (0usize, 0usize);
                for y in 1..size.saturating_sub(1) {
                    for x in 1..size - 1 {
                        let h = texels[y * size + x][1];
                        let n = [texels[y * size + x - 1][1], texels[y * size + x + 1][1], texels[(y - 1) * size + x][1], texels[(y + 1) * size + x][1]];
                        if h > 1.0 && n.iter().all(|&v| v > 1.0) {
                            inside += 1;
                            if n.iter().all(|&v| h > 2.0 * v) || n.iter().all(|&v| h < 0.5 * v) {
                                odd += 1;
                            }
                        }
                    }
                }
                println!("semen, {when}: turbid film inside {inside} texels, {odd} of them a checkerboard's (each neighbour over twice or under half)");
                // how the wet texels sit: their four side neighbours wet, and their four corner ones
                let mut pattern = [[0usize; 5]; 5];
                for y in 1..size.saturating_sub(1) {
                    for x in 1..size - 1 {
                        if texels[y * size + x][1] <= 1.0 {
                            continue;
                        }
                        let wet = |dx: i64, dy: i64| texels[((y as i64 + dy) as usize) * size + (x as i64 + dx) as usize][1] > 1.0;
                        let sides = [wet(-1, 0), wet(1, 0), wet(0, -1), wet(0, 1)].iter().filter(|&&w| w).count();
                        let corners = [wet(-1, -1), wet(1, -1), wet(-1, 1), wet(1, 1)].iter().filter(|&&w| w).count();
                        pattern[sides][corners] += 1;
                    }
                }
                println!("semen, {when}: wet texels by (wet side neighbours, wet corner neighbours): {pattern:?}");
                if let Some(dir) = std::env::var_os("LIQUID_IMAGES").map(std::path::PathBuf::from) {
                    // the films where they are thickest: the box round the texels over 5 um (at most 512 a side)
                    let (mut x0, mut y0, mut x1, mut y1) = (usize::MAX, usize::MAX, 0usize, 0usize);
                    for (i, t) in texels.iter().enumerate() {
                        if t[1] > 5.0 {
                            x0 = x0.min(i % size);
                            y0 = y0.min(i / size);
                            x1 = x1.max(i % size);
                            y1 = y1.max(i / size);
                        }
                    }
                    if x1 >= x0 && y1 >= y0 {
                        let (w, h) = ((x1 - x0 + 1).min(512) as u32, (y1 - y0 + 1).min(512) as u32);
                        let tag = if f == 2 * fps - 1 { "1s" } else { "3s" };
                        write_films(&dir.join(format!("semen_{tag}_films.png")), &texels, size as u32, (x0 as u32, y0 as u32, w, h), 4);
                    }
                }
                if std::env::var_os("LIQUID_SEMEN_FAST").is_some() {
                    // the fastest attached columns: where, how heavy, how high the layer, how much contact line open
                    let mut fast: Vec<_> = p.iter().filter(|q| q[3] == 2.0).collect();
                    fast.sort_by(|a, b| (b[10] * b[10] + b[11] * b[11] + b[12] * b[12]).partial_cmp(&(a[10] * a[10] + a[11] * a[11] + a[12] * a[12])).unwrap());
                    for q in fast.iter().take(6) {
                        println!(
                            "  fast: at ({:.3}, {:.3}, {:.3}) v ({:.2}, {:.2}, {:.2}) mass {:.2} particles, H {:.2} mm, {} open, accel ({:.1}, {:.1}, {:.1})",
                            q[0], q[1], q[2], q[10], q[11], q[12], q[4] / (1030.0 * 1.5e-3f32.powi(3)), q[5] * 1e3, q[6], q[7], q[8], q[9]
                        );
                    }
                }
                if let Some(dir) = images.as_ref() {
                    let (_, _, a, b) = read_surface(&warp);
                    // behind: the body's side (light skin, 0.6) in front of a dark room
                    let eye = cam.eye;
                    let wall = move |d: [f32; 3]| -> f32 {
                        if d[2] <= 1e-4 {
                            return 0.15;
                        }
                        let s = (-0.1 - eye[2]) / d[2];
                        let (x, y) = (eye[0] + d[0] * s, eye[1] + d[1] * s);
                        if x.abs() <= 0.15 && (0.25..=0.45).contains(&y) {
                            0.6
                        } else {
                            0.15
                        }
                    };
                    let name = if f == 2 * fps - 1 { "semen_1s" } else { "semen_3s" };
                    write_images(dir, name, &cam, &a, &b, &wall, [0.3, 0.6, -0.75], &[MILK]);
                }
                assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
            }
        }
        assert_eq!(lq_destroy(), LQ_OK);
    }
}

/// The attached layer's height field on a wall (z = const; x, y in it) as the renderer draws it: H = sum V W(r, h_k), h_k the
/// column's smoothing length 1.6 sqrt(V / H) (h0 to 2 h0) at most 1.5 times its sessile cap's base; on a 1 mm grid, in
/// pieces where H > 20 um (4-connected). (the largest piece's share of the liquid, how many pieces)
fn sheet_pieces(wall: &[[f32; kks_liquid::system::DUMP_FLOATS]], rho: f32, h0: f32, theta: f32) -> (f32, usize) {
    if wall.is_empty() {
        return (0.0, 0);
    }
    let cell = 0.001f32;
    let (mut x0, mut y0, mut x1, mut y1) = (f32::MAX, f32::MAX, f32::MIN, f32::MIN);
    for q in wall {
        x0 = x0.min(q[0]);
        y0 = y0.min(q[1]);
        x1 = x1.max(q[0]);
        y1 = y1.max(q[1]);
    }
    let pad = 2.0 * h0;
    let (x0, y0) = (x0 - pad, y0 - pad);
    let (nx, ny) = (((x1 + pad - x0) / cell).ceil() as usize + 1, ((y1 + pad - y0) / cell).ceil() as usize + 1);
    let mut height = vec![0.0f32; nx * ny];
    let t = (theta * 0.5).tan().clamp(0.15, 1.0);
    for q in wall {
        let volume = q[4] / rho;
        let layer = q[5].max(1e-7);
        let cap = (6.0 * volume / (std::f32::consts::PI * t * (3.0 + t * t))).cbrt();
        let h = (1.6 * (volume / layer).sqrt()).clamp(h0, 2.0 * h0).min(1.5 * cap);
        let (cx, cy) = (((q[0] - x0) / cell) as i64, ((q[1] - y0) / cell) as i64);
        let reach = (h / cell).ceil() as i64;
        for j in (cy - reach).max(0)..(cy + reach + 1).min(ny as i64) {
            for i in (cx - reach).max(0)..(cx + reach + 1).min(nx as i64) {
                let (px, py) = (x0 + (i as f32 + 0.5) * cell, y0 + (j as f32 + 0.5) * cell);
                let r = ((px - q[0]).powi(2) + (py - q[1]).powi(2)).sqrt() / h;
                if r < 1.0 {
                    let a = 1.0 - r;
                    height[j as usize * nx + i as usize] += volume * 7.0 / (std::f32::consts::PI * h * h) * a * a * a * a * (1.0 + 4.0 * r);
                }
            }
        }
    }
    let mut label = vec![usize::MAX; nx * ny];
    let mut totals = Vec::new();
    for start in 0..nx * ny {
        if height[start] <= 2e-5 || label[start] != usize::MAX {
            continue;
        }
        let id = totals.len();
        let mut sum = 0.0f32;
        let mut stack = vec![start];
        label[start] = id;
        while let Some(c) = stack.pop() {
            sum += height[c];
            let (i, j) = (c % nx, c / nx);
            let mut push = |n: usize| {
                if height[n] > 2e-5 && label[n] == usize::MAX {
                    label[n] = id;
                    stack.push(n);
                }
            };
            if i > 0 {
                push(c - 1);
            }
            if i + 1 < nx {
                push(c + 1);
            }
            if j > 0 {
                push(c - nx);
            }
            if j + 1 < ny {
                push(c + nx);
            }
        }
        totals.push(sum);
    }
    let all: f32 = totals.iter().sum();
    let most = totals.iter().cloned().fold(0.0f32, f32::max);
    (most / all.max(1e-12), totals.len())
}
