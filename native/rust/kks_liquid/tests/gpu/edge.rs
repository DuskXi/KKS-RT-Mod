//! LIQUID_ONLY=edge (design section 47): a lump of semen hanging on the lower edge of a thin plate (3 mm, tilted 30 degrees)
//! that moves to and fro across that edge like a body in an H scene (3 cm each way, twice a second: at most 0.38 m/s,
//! 4.7 m/s^2), over a floor, 20 s. Liquid on a moving surface moves with it; what leaves an edge leaves with the surface's
//! velocity and its own, and falls: no particle may go faster than twice the plate's fastest (sloshing on it) plus free
//! fall from the plate to the floor (2.4 m/s), and columns must not leave the edge and land again by the dozen frame after
//! frame (in the game they did, while speeds grew to 29 m/s). The plate stands still for the first second while the lump
//! settles: nothing may leave it then but a drop now and then.
//! The two errors it found: a free particle joining the layer was set beside a column on the plane of that column's face,
//! past the edge too, with no surface under it: it left the next substep and joined again, every substep (1144 times in half
//! a second on the still plate); and the edge took the surface's velocity off twice (141 columns left the swinging plate
//! where 5 should).
//! The host's first moving mesh: the plate's transform this frame and the last in its record (NowRow, PrevRow), its
//! positions as MeshPrevPositions too (Kind bit 4), the top level rebuilt each frame.

use crate::common::*;
use crate::view::*;
use kks_liquid::gpu::counter;
use kks_liquid::state::{MS_COUNT, STAT_COUNT};
use kks_liquid::*;

const FLOOR: i32 = 81;
const PLATE: i32 = 82;

/// A closed box (outward faces), its uvs a square per face
pub fn slab(c: [f32; 3], e: [f32; 3]) -> (Vec<f32>, Vec<u32>, Vec<f32>) {
    let (mut p, mut ix, mut uv) = (Vec::new(), Vec::new(), Vec::new());
    // (normal axis, sign, u axis, v axis): u x v along the normal's sign
    let faces = [(1usize, 1.0f32, 2usize, 0usize), (1, -1.0, 0, 2), (0, 1.0, 1, 2), (0, -1.0, 2, 1), (2, 1.0, 0, 1), (2, -1.0, 1, 0)];
    for (n, sign, u, v) in faces {
        let first = (p.len() / 3) as u32;
        for (su, sv) in [(-1.0f32, -1.0f32), (1.0, -1.0), (1.0, 1.0), (-1.0, 1.0)] {
            let mut q = c;
            q[n] += sign * e[n];
            q[u] += su * e[u];
            q[v] += sv * e[v];
            p.extend_from_slice(&q);
            uv.extend_from_slice(&[0.5 + 0.5 * su, 0.5 + 0.5 * sv]);
        }
        ix.extend_from_slice(&[first, first + 1, first + 2, first, first + 2, first + 3]);
    }
    (p, ix, uv)
}

pub fn translation(x: f32) -> [f32; 12] {
    [1.0, 0.0, 0.0, x, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0]
}

/// The plate's transform: tilted by TILT about z (its face down towards +x), its centre at (x, 0.3, 0)
const TILT: f32 = 30.0 * std::f32::consts::PI / 180.0;
fn plate_at(x: f32) -> [f32; 12] {
    let (s, c) = TILT.sin_cos();
    [c, s, 0.0, x, -s, c, 0.0, 0.3, 0.0, 0.0, 1.0, 0.0]
}

/// Two GeometryRecords (RECORD_WORDS each): the floor (slot 0, static), the plate (slot 1, its transform now and last frame)
pub fn records(now: [f32; 12], prev: [f32; 12]) -> Vec<u32> {
    let mut r = vec![0u32; 2 * RECORD_WORDS];
    let identity = translation(0.0);
    for (k, (slot, kind, now, prev)) in [(0u32, 4u32, identity, identity), (1, 4 | 16, now, prev)].into_iter().enumerate() {
        let base = k * RECORD_WORDS;
        r[base + 1] = slot;
        r[base + 7] = kind;
        for row in 0..3 {
            for col in 0..4 {
                r[base + 112 / 4 + row * 4 + col] = prev[row * 4 + col].to_bits();
                r[base + 160 / 4 + row * 4 + col] = now[row * 4 + col].to_bits();
            }
        }
    }
    r
}

pub fn a_lump_on_a_moving_edge() {
    unsafe {
        let mut warp = Warp::new();
        let heap = BridgeHeap::new(&warp.dev);
        let f = 2.0f32;
        let floor = Mesh::new(&warp, &heap, 0, vec![-f, 0.0, -f, f, 0.0, -f, f, 0.0, f, -f, 0.0, f], [0.0, 1.0, 0.0], vec![0, 2, 1, 0, 3, 2], vec![0.0, 0.0, 1.0, 0.0, 1.0, 1.0, 0.0, 1.0]);
        let (p, ix, uv) = slab([0.0, 0.0, 0.0], [0.04, 0.0015, 0.04]);
        let plate = Mesh::new(&warp, &heap, 1, p, [0.0, 1.0, 0.0], ix, uv);
        let words = (plate.positions.len() * 2) as u32;
        heap.raw_view(&warp.dev, Some(&plate.gpu_positions), words, heap.layout.mesh_prev_positions + 1);
        let (floor_blas, _s0) = warp.blas(floor.gpu_positions.GetGPUVirtualAddress(), 4, 12, Some((floor.gpu_indices.GetGPUVirtualAddress(), 6)));
        let (plate_blas, _s1) =
            warp.blas(plate.gpu_positions.GetGPUVirtualAddress(), (plate.positions.len() / 3) as u32, 12, Some((plate.gpu_indices.GetGPUVirtualAddress(), plate.indices.len() as u32)));
        warp.run();
        let owners = [floor.owner(FLOOR, 0), plate.owner(PLATE, 1)];
        std::env::set_var("LIQUID_DUMP", "1");
        assert_eq!(lq_create(&heap.create_info(&warp)), LQ_OK);
        assert_eq!(lq_set_mesh(PLATE, 1, -1), LQ_OK); // closed
        let mut settings = [0.0f32; 23];
        settings[..18].copy_from_slice(&[1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 30.0, 200.0, -50.0, 0.05, 0.8, 1.0, 0.0, 1.0, 1.0]);
        settings[18] = 1.0;
        settings[19] = 1.5;
        settings[20] = 65536.0;
        settings[22] = 1.0;
        assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
        let semen: [f32; 18] = [1030.0, 30.0, 0.05, 20.0, 0.8, 0.05, 0.01, 0.0, 80.0, 0.05, 0.92, 0.92, 0.86, 1.0, 0.08, 1.5, 3.9, 0.055];
        assert_eq!(lq_set_type(1, semen.as_ptr(), 18), LQ_OK);
        let skin = [95.0f32, 65.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0];
        assert_eq!(lq_set_wetting(0, skin.as_ptr(), 8), LQ_OK);
        let cam = Camera::new([0.0, 0.45, -0.25], [0.0, 0.3, 0.0], [0.0, 1.0, 0.0], 256, 256);
        let fps = test_fps().round() as i32;
        // still for the first second (the lump settles on the edge), then to and fro
        let plate_x = |frame: i32| if frame < fps { 0.0 } else { 0.03 * (2.0 * 2.0 * std::f32::consts::PI * (frame - fps) as f32 / fps as f32).sin() };
        let mut stats = [0i32; STAT_COUNT];
        let mut ms = [0f32; MS_COUNT];
        let (mut fastest, mut churn, mut left, mut landed) = (0i32, 0, 0i64, 0i64);
        // why columns left (over an edge, pulled off, inside), and the leaving while the plate still stood (0.5 - 1 s)
        let (mut over_edge, mut pulled, mut inside, mut left_still) = (0i64, 0i64, 0i64, 0i64);
        for frame in 0..20 * fps {
            let (now, prev) = (plate_at(plate_x(frame)), plate_at(plate_x(frame - 1)));
            let (tlas, _scratch, _instances) = warp.tlas_many(&[(&floor_blas, 0, 0x04, translation(0.0)), (&plate_blas, 1, 0x01, now)]);
            warp.run();
            let table = upload(&warp.dev, as_bytes(&records(now, prev)));
            // 0.3 mL set on the plate 5 mm above its lower edge (4 mL/s for 0.075 s of simulated time): it spreads over the
            // edge and hangs there
            let mut e = [0.0f32; 16];
            e[0] = 3.0;
            e[1] = 1.0;
            let (s, c) = TILT.sin_cos();
            e[2..5].copy_from_slice(&[0.035 * c, 0.3 - 0.035 * s + 0.02, 0.0]);
            e[5..8].copy_from_slice(&[0.0, -1.0, 0.0]);
            e[8] = 0.004;
            e[9] = 0.3;
            e[15] = 0.075;
            frame_boxes(&mut warp, &heap, &owners, table.GetGPUVirtualAddress(), tlas.GetGPUVirtualAddress(), frame, &e, &[], &cam);
            assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
            if frame >= fps / 2 && frame < fps {
                left_still += i64::from(stats[counter::DETACHED]);
            }
            if frame >= fps {
                over_edge += i64::from(stats[counter::DETACH_EDGE]);
                pulled += i64::from(stats[counter::DETACH_PULLED]);
                inside += i64::from(stats[counter::DETACH_INSIDE]);
                fastest = fastest.max(stats[counter::FASTEST]);
                left += i64::from(stats[counter::DETACHED]);
                landed += i64::from(stats[counter::ATTACHED_NEW]);
                if stats[counter::DETACHED] > 10 && stats[counter::ATTACHED_NEW] > 10 {
                    churn += 1;
                }
            }
            if frame % (5 * fps) == 5 * fps - 1 {
                let p = dump(1);
                let on_plate = p.iter().filter(|q| q[3] == 2.0 && q[1] > 0.2).count();
                let low = p.iter().filter(|q| q[1] > 0.2).map(|q| q[1]).fold(1.0f32, f32::min);
                let on_floor = p.iter().filter(|q| q[1] < 0.05).count();
                println!(
                    "edge {:.0} s: {} particles ({on_plate} on the plate, {on_floor} on the floor, {} free; lowest on the plate {:.1} mm under its centre); since 1 s: fastest {} mm/s, {left} left a surface, {landed} landed ({over_edge} over the edge, {pulled} pulled off, {inside} inside), {churn} frames with over 10 of each; {left_still} left while the plate stood",
                    f64::from(frame + 1) / f64::from(fps),
                    p.len(),
                    p.iter().filter(|q| q[3] == 1.0).count(),
                    (0.3 - low) * 1000.0,
                    fastest
                );
            }
        }
        // twice the plate's fastest (0.38 m/s) and free fall from it to the floor (sqrt(2 g 0.3) = 2.4 m/s), with room
        assert!(fastest < 3600, "a particle at {fastest} mm/s: energy from nowhere");
        assert!(churn < fps, "{churn} frames where over 10 columns left a surface and over 10 landed");
        // a still plate: a drop may fall off now and then, not one a frame (a column set past the edge left and joined again
        // every substep, 1144 times in that half second)
        assert!(left_still < i64::from(fps / 2), "{left_still} columns left a surface in half a second on a still plate");
        assert_eq!(lq_destroy(), LQ_OK);
        assert_eq!(warp.check("after destroy"), 0);
    }
}
