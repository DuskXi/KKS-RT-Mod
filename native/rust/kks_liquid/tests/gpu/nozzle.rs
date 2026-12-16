//! LIQUID_ONLY=nozzle (design section 56): a jet born inside its own nozzle leaves through the outlet. A glans (a closed box
//! 3 x 3 x 4 cm) on a shaft (a closed box behind it, running 5 mm into it: one body of parts), the nozzle 3 mm behind its tip,
//! the jet straight ahead (+z) at 1 m/s, 10 mL/s for 0.1 s. Every particle starts at the tip and goes on ahead of it: none on
//! the glans' sides, none behind its tip, none inside it.

use crate::common::*;
use crate::edge::slab;
use crate::view::*;
use kks_liquid::gpu::counter;
use kks_liquid::state::{MS_COUNT, STAT_COUNT};
use kks_liquid::*;

const FLOOR: i32 = 92;
const MALE: i32 = 93;

pub fn a_jet_from_inside_its_nozzle() {
    unsafe {
        let mut warp = Warp::new();
        let heap = BridgeHeap::new(&warp.dev);
        let f = 2.0f32;
        let floor = Mesh::new(&warp, &heap, 0, vec![-f, 0.0, -f, f, 0.0, -f, f, 0.0, f, -f, 0.0, f], [0.0, 1.0, 0.0], vec![0, 2, 1, 0, 3, 2], vec![0.0, 0.0, 1.0, 0.0, 1.0, 1.0, 0.0, 1.0]);
        // the glans: x, y within 1.5 cm of (0, 0.3), z -0.02 .. 0.02; the shaft: 2.4 cm across, z -0.12 .. -0.015
        let (mut p, mut ix, mut uv) = slab([0.0, 0.3, 0.0], [0.015, 0.015, 0.02]);
        let (p2, ix2, uv2) = slab([0.0, 0.3, -0.0675], [0.012, 0.012, 0.0525]);
        let base = (p.len() / 3) as u32;
        p.extend_from_slice(&p2);
        ix.extend(ix2.iter().map(|i| i + base));
        uv.extend_from_slice(&uv2);
        let male = Mesh::new(&warp, &heap, 1, p, [0.0, 0.0, 1.0], ix, uv);
        let (floor_blas, _s0) = warp.blas(floor.gpu_positions.GetGPUVirtualAddress(), 4, 12, Some((floor.gpu_indices.GetGPUVirtualAddress(), 6)));
        let (male_blas, _s1) =
            warp.blas(male.gpu_positions.GetGPUVirtualAddress(), (male.positions.len() / 3) as u32, 12, Some((male.gpu_indices.GetGPUVirtualAddress(), male.indices.len() as u32)));
        let identity = [1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0];
        let (tlas, _scratch, _instances) = warp.tlas_many(&[(&floor_blas, 0, 0x04, identity), (&male_blas, 1, 0x01, identity)]);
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
        let owners = [floor.owner(FLOOR, 0), male.owner(MALE, 1)];
        std::env::set_var("LIQUID_DUMP", "1");
        assert_eq!(lq_create(&heap.create_info(&warp)), LQ_OK);
        assert_eq!(lq_set_mesh(MALE, 1, -1), LQ_OK); // closed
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
        let cam = Camera::new([0.2, 0.4, 0.0], [0.0, 0.3, 0.0], [0.0, 1.0, 0.0], 256, 256);
        let character = [-0.2f32, 0.15, -0.25, 0.2, 0.45, 0.25];
        let fps = test_fps().round() as i32;
        let mut stats = [0i32; STAT_COUNT];
        let mut ms = [0f32; MS_COUNT];
        let mut pushed = 0i64;
        let (mut behind_most, mut inside_most, mut checked, mut off_most) = (0usize, 0usize, 0usize, 0usize);
        for frame in 0..fps / 2 {
            let mut e = [0.0f32; 16];
            e[0] = 8.0;
            e[1] = 1.0;
            e[2..5].copy_from_slice(&[0.0, 0.3, 0.017]);
            e[5..8].copy_from_slice(&[0.0, 0.0, 1.0]);
            e[8] = 0.01;
            e[9] = 1.0;
            e[14] = 1.5;
            e[15] = 0.1;
            frame_boxes(&mut warp, &heap, &owners, table.GetGPUVirtualAddress(), tlas.GetGPUVirtualAddress(), frame, &e, &character, &cam);
            assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
            pushed += i64::from(stats[counter::PUSHED]);
            // while it lets out and just after: where the liquid is
            if frame < fps / 6 {
                let p: Vec<_> = [0, 1].iter().flat_map(|&l| dump(l)).collect();
                // behind the tip: z under its face (0.02), not on the floor
                let behind = p.iter().filter(|q| q[2] < 0.019 && q[1] > 0.05).count();
                let inside = p.iter().filter(|q| q[0].abs() < 0.014 && (q[1] - 0.3).abs() < 0.014 && q[2] > -0.019 && q[2] < 0.019).count();
                // off the jet's axis by more than the glans' half width within 1 cm ahead of its tip (gravity bends the jet by
                // under half a millimetre there): born on its sides
                let off = p.iter().filter(|q| q[2] < 0.03 && q[1] > 0.05 && (q[0] * q[0] + (q[1] - 0.3) * (q[1] - 0.3)).sqrt() > 0.0145).count();
                off_most = off_most.max(off);
                behind_most = behind_most.max(behind);
                inside_most = inside_most.max(inside);
                checked = checked.max(p.len());
            }
        }
        println!("nozzle: {pushed} born inside and moved out; while it let out (up to {checked} particles): at most {off_most} off the jet's axis (born on the glans' sides), {behind_most} behind the tip, {inside_most} inside the glans");
        assert!(pushed > 0 && checked > 0, "no particle was born inside the glans");
        assert!(off_most == 0 && behind_most == 0 && inside_most == 0, "{off_most} off the axis, {behind_most} behind the tip, {inside_most} inside the glans");
        assert_eq!(lq_destroy(), LQ_OK);
        assert_eq!(warp.check("after destroy"), 0);
    }
}

/// LIQUID_ONLY=pressed (design section 57): a body pressed into the floor (a closed box, its bottom 1 cm under the floor's
/// surface, as her back on the tatami), a jet born inside it 5 mm over the floor, aimed down. Liquid cannot be inside any
/// solid, the floor neither: the way out of the body is not under the floor (nearest, 1.5 cm down through the box's bottom)
/// but up through its top. None of it under the floor (there it fell for good with nothing below it)
pub fn a_body_pressed_into_the_floor() {
    unsafe {
        let mut warp = Warp::new();
        let heap = BridgeHeap::new(&warp.dev);
        let f = 2.0f32;
        let floor = Mesh::new(&warp, &heap, 0, vec![-f, 0.0, -f, f, 0.0, -f, f, 0.0, f, -f, 0.0, f], [0.0, 1.0, 0.0], vec![0, 2, 1, 0, 3, 2], vec![0.0, 0.0, 1.0, 0.0, 1.0, 1.0, 0.0, 1.0]);
        let (p, ix, uv) = slab([0.0, 0.04, 0.0], [0.12, 0.05, 0.1]); // y -0.01 .. 0.09
        let body = Mesh::new(&warp, &heap, 1, p, [0.0, 1.0, 0.0], ix, uv);
        let (floor_blas, _s0) = warp.blas(floor.gpu_positions.GetGPUVirtualAddress(), 4, 12, Some((floor.gpu_indices.GetGPUVirtualAddress(), 6)));
        let (body_blas, _s1) =
            warp.blas(body.gpu_positions.GetGPUVirtualAddress(), (body.positions.len() / 3) as u32, 12, Some((body.gpu_indices.GetGPUVirtualAddress(), body.indices.len() as u32)));
        let identity = [1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0];
        let (tlas, _scratch, _instances) = warp.tlas_many(&[(&floor_blas, 0, 0x04, identity), (&body_blas, 1, 0x01, identity)]);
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
        // the floor a room's mesh (its records are not a character's)
        let mut floor_owner = floor.owner(FLOOR, 0);
        floor_owner.room = 1;
        let owners = [floor_owner, body.owner(MALE, 1)];
        std::env::set_var("LIQUID_DUMP", "1");
        assert_eq!(lq_create(&heap.create_info(&warp)), LQ_OK);
        assert_eq!(lq_set_mesh(MALE, 1, -1), LQ_OK);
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
        let cam = Camera::new([0.0, 0.3, -0.4], [0.0, 0.05, 0.0], [0.0, 1.0, 0.0], 256, 256);
        let character = [-0.3f32, -0.1, -0.3, 0.3, 0.3, 0.3];
        let fps = test_fps().round() as i32;
        let mut stats = [0i32; STAT_COUNT];
        let mut ms = [0f32; MS_COUNT];
        let (mut under_most, mut pushed) = (0usize, 0i64);
        for frame in 0..fps {
            let mut e = [0.0f32; 16];
            e[0] = 10.0;
            e[1] = 1.0;
            e[2..5].copy_from_slice(&[0.0, 0.005, 0.0]);
            e[5..8].copy_from_slice(&[0.0, -1.0, 0.0]);
            e[8] = 0.01;
            e[9] = 1.0;
            e[14] = 1.5;
            e[15] = 0.2;
            frame_boxes(&mut warp, &heap, &owners, table.GetGPUVirtualAddress(), tlas.GetGPUVirtualAddress(), frame, &e, &character, &cam);
            assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
            pushed += i64::from(stats[counter::PUSHED]);
            let p: Vec<_> = [0, 1].iter().flat_map(|&l| dump(l)).collect();
            under_most = under_most.max(p.iter().filter(|q| q[1] < -0.003).count());
        }
        println!("pressed: {pushed} born inside the body and moved out; at most {under_most} under the floor");
        assert!(pushed > 0, "none was born inside the body");
        assert!(under_most == 0, "{under_most} particles under the floor");
        assert_eq!(lq_destroy(), LQ_OK);
        assert_eq!(warp.check("after destroy"), 0);
    }
}
