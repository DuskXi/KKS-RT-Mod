//! LIQUID_ONLY=sweep (design section 51): a thin part of a body moving through liquid in the air. A vertical plate 3 mm thick
//! (10 x 10 cm, a closed mesh, in a character's box) stands beside a falling column of water (1.5 mm particles, 10 mL/s from
//! 0.45 m), then crosses it at 1.5 m/s (an H scene's thrust; 2.5 cm a frame at 60 frames a second, eight times its
//! thickness) and stops past it. Liquid cannot pass through a solid: what of the column was in the plate's way is struck by
//! its leading face (on it, or thrown ahead), and the strip it swept is empty of the liquid that was there. Counted the frame
//! after it crossed: the particles left in the strip it swept that frame (from its leading face's place before to its
//! trailing face's now; in its lower half: the column's newer part falls into the strip afterwards, rightly, from above;
//! liquid behind where it stood before was never in its way), and the particles on its leading face or ahead of it.

use crate::common::*;
use crate::edge::{records, slab, translation};
use crate::view::*;
use kks_liquid::gpu::counter;
use kks_liquid::state::{MS_COUNT, STAT_COUNT};
use kks_liquid::*;

const FLOOR: i32 = 83;
const PLATE: i32 = 84;
const HALF: [f32; 3] = [0.0015, 0.05, 0.05]; // the plate's half sizes: 3 mm thick along x
const Y: f32 = 0.25; // its centre's height

pub fn a_plate_through_a_falling_column() {
    unsafe {
        let mut warp = Warp::new();
        let heap = BridgeHeap::new(&warp.dev);
        let f = 2.0f32;
        let floor = Mesh::new(&warp, &heap, 0, vec![-f, 0.0, -f, f, 0.0, -f, f, 0.0, f, -f, 0.0, f], [0.0, 1.0, 0.0], vec![0, 2, 1, 0, 3, 2], vec![0.0, 0.0, 1.0, 0.0, 1.0, 1.0, 0.0, 1.0]);
        let (p, ix, uv) = slab([0.0, 0.0, 0.0], HALF);
        let plate = Mesh::new(&warp, &heap, 1, p, [1.0, 0.0, 0.0], ix, uv);
        let words = (plate.positions.len() * 2) as u32;
        heap.raw_view(&warp.dev, Some(&plate.gpu_positions), words, heap.layout.mesh_prev_positions + 1);
        let (floor_blas, _s0) = warp.blas(floor.gpu_positions.GetGPUVirtualAddress(), 4, 12, Some((floor.gpu_indices.GetGPUVirtualAddress(), 6)));
        let (plate_blas, _s1) =
            warp.blas(plate.gpu_positions.GetGPUVirtualAddress(), (plate.positions.len() / 3) as u32, 12, Some((plate.gpu_indices.GetGPUVirtualAddress(), plate.indices.len() as u32)));
        warp.run();
        let owners = [floor.owner(FLOOR, 0), plate.owner(PLATE, 1)];
        std::env::set_var("LIQUID_DUMP", "1");
        assert_eq!(lq_create(&heap.create_info(&warp)), LQ_OK);
        assert_eq!(lq_set_mesh(PLATE, 1, -1), LQ_OK); // closed: a body's part
        let mut settings = [0.0f32; 23];
        settings[..18].copy_from_slice(&[1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 30.0, 200.0, -50.0, 0.05, 0.8, 1.0, 0.0, 1.0, 1.0]);
        settings[18] = 1.0;
        settings[19] = 1.5;
        settings[20] = 65536.0;
        settings[22] = 1.0;
        assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
        let skin = [95.0f32, 65.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0];
        assert_eq!(lq_set_wetting(0, skin.as_ptr(), 8), LQ_OK);
        let cam = Camera::new([0.0, 0.3, -0.5], [0.0, 0.25, 0.0], [0.0, 1.0, 0.0], 256, 256);
        let fps = test_fps().round() as i32;
        // still at x = -0.15 for a second, then +x at 1.5 m/s to x = +0.15, still there
        let plate_x = |frame: i32| (-0.15 + 1.5 * (frame - fps).max(0) as f32 / fps as f32).min(0.15);
        // the character's box round the plate's way
        let character = [-0.3f32, 0.1, -0.15, 0.3, 0.4, 0.15];
        let mut stats = [0i32; STAT_COUNT];
        let mut ms = [0f32; MS_COUNT];
        let mut result = None;
        let (mut crossings, mut pushed) = (0i64, 0i64);
        for frame in 0..2 * fps {
            let (now, prev) = (translation(plate_x(frame)), translation(plate_x(frame - 1)));
            let mut now_at = now;
            now_at[7] = Y;
            let mut prev_at = prev;
            prev_at[7] = Y;
            let (tlas, _scratch, _instances) = warp.tlas_many(&[(&floor_blas, 0, 0x04, translation(0.0)), (&plate_blas, 1, 0x01, now_at)]);
            warp.run();
            let table = upload(&warp.dev, as_bytes(&records(now_at, prev_at)));
            // water straight down from 0.45 m, 0.5 m/s, 10 mL/s, in 1.5 mm particles, all along
            let mut e = [0.0f32; 16];
            e[0] = 5.0;
            e[1] = 0.0;
            e[2..5].copy_from_slice(&[0.0, 0.45, 0.0]);
            e[5..8].copy_from_slice(&[0.0, -1.0, 0.0]);
            e[8] = 0.01;
            e[9] = 0.5;
            e[14] = 1.5;
            frame_boxes(&mut warp, &heap, &owners, table.GetGPUVirtualAddress(), tlas.GetGPUVirtualAddress(), frame, &e, &character, &cam);
            assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
            if frame > fps {
                crossings += i64::from(stats[counter::CROSSINGS]);
                pushed += i64::from(stats[counter::PUSHED]);
            }
            // the frame after its trailing face passed the column (2 cm past x = 0)
            let x = plate_x(frame);
            if result.is_none() && x - HALF[0] > 0.02 {
                let all: Vec<_> = [0, 1].iter().flat_map(|&l| dump(l)).collect();
                let in_strip = |q: &[f32; kks_liquid::system::DUMP_FLOATS]| q[2].abs() < HALF[2] && q[1] > Y - HALF[1] && q[1] < Y;
                // behind it in the strip it swept this frame
                let before = plate_x(frame - 1) + HALF[0];
                let behind = all.iter().filter(|q| in_strip(q) && q[0] > before && q[0] < x - HALF[0] - 0.001).count();
                // on its leading face, or thrown ahead of it
                let ahead = all.iter().filter(|q| in_strip(q) && q[0] > x + HALF[0] - 0.001).count();
                println!(
                    "sweep, plate from x = {:.3} to {:.3} m: {} particles left in the strip it swept (lower half), {} on its leading face or ahead; {} alive",
                    plate_x(frame - 1),
                    x,
                    behind,
                    ahead,
                    all.len()
                );
                result = Some((behind, ahead));
            }
        }
        let (behind, ahead) = result.expect("the plate crossed the column");
        println!("sweep: since it started, {crossings} particles a surface passed over, {pushed} pushed out");
        assert!(ahead > 0, "the plate struck none of the column");
        // (14 left and 8 struck before section 51; after it 0 - 1 on the graphics card, 3 - 4 on WARP)
        assert!(behind * 5 <= ahead, "{behind} particles left behind the plate where it passed (it struck {ahead})");
        assert_eq!(lq_destroy(), LQ_OK);
        assert_eq!(warp.check("after destroy"), 0);
    }
}
