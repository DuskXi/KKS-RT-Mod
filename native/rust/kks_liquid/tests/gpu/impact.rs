//! LIQUID_ONLY=impact (design section 57): semen jetted up onto the underside of a slope, as onto a chin or a neck from below
//! (a live paizuri test: the gel sprayed from its landing as a burst of round dots over 5 - 10 cm, fastest up to 29.7 m/s).
//! A jet of D = 3.2 mm (12 mL/s at 1.5 m/s: 8 mm2) straight up from 10 cm under a plate tilted 45 degrees (closed, a
//! character's), 1 s, the floor 0.25 m under the nozzle. What physics says: no splash (We 122, Re 98 at the Cross model's
//! high-shear viscosity: Mundo's K = We^0.5 Re^0.25 = 35 < 57.7), each bit of the jet spreads to beta_max D ~ Re^0.2 D = 8 mm
//! and stops (the yield stress holds it), a connected ribbon; nothing faster than the jet and a fall from the plate to the
//! floor (3.3 m/s). Printed: the fastest, the pieces on the plate and the beads among them (3 particles or fewer), the
//! deposit's width across the slope. LIQUID_IMPACT_SPACING: the fine layer's spacing in mm (1.5; 0.75 the control: a
//! numerical setting: if the dots stay, only smaller, the physics is wrong; if they close into a ribbon, it is resolution).

use crate::common::*;
use crate::edge::slab;
use crate::puddle::pieces;
use crate::view::*;
use kks_liquid::gpu::counter;
use kks_liquid::state::{MS_COUNT, STAT_COUNT};
use kks_liquid::*;

const FLOOR: i32 = 94;
const PLATE: i32 = 95;

pub fn a_jet_up_onto_a_slope() {
    unsafe {
        let mut warp = Warp::new();
        let heap = BridgeHeap::new(&warp.dev);
        let f = 2.0f32;
        let floor = Mesh::new(&warp, &heap, 0, vec![-f, 0.0, -f, f, 0.0, -f, f, 0.0, f, -f, 0.0, f], [0.0, 1.0, 0.0], vec![0, 2, 1, 0, 3, 2], vec![0.0, 0.0, 1.0, 0.0, 1.0, 1.0, 0.0, 1.0]);
        // the plate: 16 x 16 cm, 3 mm thick, centred 10 cm over the nozzle, turned 45 degrees about z (its underside faces down
        // and towards -x: the jet meets it at 45 degrees and the liquid runs down its underside towards -x... as on a chin)
        let (mut p, ix, uv) = slab([0.0, 0.0, 0.0], [0.08, 0.0015, 0.08]);
        let (s45, c45) = std::f32::consts::FRAC_PI_4.sin_cos();
        for v in p.chunks_exact_mut(3) {
            let (x, y) = (v[0], v[1]);
            v[0] = c45 * x - s45 * y;
            v[1] = 0.35 + s45 * x + c45 * y;
        }
        let plate = Mesh::new(&warp, &heap, 1, p, [0.0, -1.0, 0.0], ix, uv);
        let (floor_blas, _s0) = warp.blas(floor.gpu_positions.GetGPUVirtualAddress(), 4, 12, Some((floor.gpu_indices.GetGPUVirtualAddress(), 6)));
        let (plate_blas, _s1) =
            warp.blas(plate.gpu_positions.GetGPUVirtualAddress(), (plate.positions.len() / 3) as u32, 12, Some((plate.gpu_indices.GetGPUVirtualAddress(), plate.indices.len() as u32)));
        let identity = [1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0];
        let (tlas, _scratch, _instances) = warp.tlas_many(&[(&floor_blas, 0, 0x04, identity), (&plate_blas, 1, 0x01, identity)]);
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
        assert_eq!(lq_set_mesh(PLATE, 1, -1), LQ_OK);
        let spacing = std::env::var("LIQUID_IMPACT_SPACING").ok().and_then(|v| v.parse::<f32>().ok()).unwrap_or(1.5);
        let mut settings = [0.0f32; 23];
        settings[..18].copy_from_slice(&[1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 30.0, 200.0, -50.0, 0.05, 0.8, 1.0, 0.0, 1.0, 1.0]);
        settings[18] = 1.0;
        settings[19] = spacing;
        settings[20] = 65536.0;
        settings[22] = 1.0;
        assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
        // semen as body-fluids.yaml has it (rho 1020, sigma 0.060, Cross 30 / 0.05 Pa s, yield stress 3.9 Pa), in the fine layer
        let semen: [f32; 18] = [1020.0, 30.0, 0.05, 20.0, 0.8, 0.06, 0.01, 0.0, 80.0, 0.05, 0.92, 0.92, 0.86, 1.0, 0.08, spacing, 3.9, 0.055];
        assert_eq!(lq_set_type(1, semen.as_ptr(), 18), LQ_OK);
        let skin = [95.0f32, 65.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0];
        assert_eq!(lq_set_wetting(0, skin.as_ptr(), 8), LQ_OK);
        let cam = Camera::new([0.0, 0.2, -0.4], [0.0, 0.35, 0.0], [0.0, 1.0, 0.0], 256, 256);
        let character = [-0.3f32, 0.15, -0.3, 0.3, 0.5, 0.3];
        let fps = test_fps().round() as i32;
        let mut stats = [0i32; STAT_COUNT];
        let mut ms = [0f32; MS_COUNT];
        let (mut fastest, mut pushed, mut left) = (0i32, 0i64, 0i64);
        for frame in 0..3 * fps {
            let mut e = [0.0f32; 16];
            e[0] = 9.0;
            e[1] = 1.0;
            e[2..5].copy_from_slice(&[0.0, 0.25, 0.0]);
            e[5..8].copy_from_slice(&[0.0, 1.0, 0.0]);
            e[8] = 0.012;
            e[9] = 1.5;
            e[14] = spacing;
            e[15] = 1.0;
            frame_boxes(&mut warp, &heap, &owners, table.GetGPUVirtualAddress(), tlas.GetGPUVirtualAddress(), frame, &e, &character, &cam);
            assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
            fastest = fastest.max(stats[counter::FASTEST]);
            pushed += i64::from(stats[counter::PUSHED]);
            left += i64::from(stats[counter::DETACHED]);
            if frame % (fps / 2) == fps / 2 - 1 {
                let all: Vec<_> = [0, 1].iter().flat_map(|&l| dump(l)).collect();
                let on: Vec<_> = all.iter().filter(|q| q[3] == 2.0 && q[1] > 0.2).copied().collect();
                let (largest, count, _) = pieces(&on, 1.6 * spacing * 1e-3);
                // the beads: pieces of 3 particles or fewer
                let beads = bead_count(&on, 1.6 * spacing * 1e-3);
                // across the slope: z; the 90 % width of the deposit there
                let mut zs: Vec<f32> = on.iter().map(|q| q[2]).collect();
                zs.sort_by(|a, b| a.partial_cmp(b).unwrap());
                let w = if zs.len() > 10 { zs[zs.len() * 95 / 100] - zs[zs.len() * 5 / 100] } else { 0.0 };
                println!(
                    "impact {:.1} s (spacing {spacing} mm): {} on the plate, {} free, {} on the floor; {count} pieces (the largest {:.0} %), {beads} beads; 90 % across the slope {:.1} mm; fastest {fastest} mm/s, {left} left a surface, {pushed} pushed out",
                    f64::from(frame + 1) / f64::from(fps),
                    on.len(),
                    all.iter().filter(|q| q[3] == 1.0).count(),
                    all.iter().filter(|q| q[1] < 0.05).count(),
                    largest * 100.0,
                    w * 1000.0
                );
            }
        }
        // the jet and a fall from the plate's lowest point to the floor (0.29 m): 3.3 m/s, with room
        assert!(fastest < 4000, "a particle at {fastest} mm/s");
        assert_eq!(lq_destroy(), LQ_OK);
        assert_eq!(warp.check("after destroy"), 0);
    }
}

/// Pieces of 3 particles or fewer (particles closer than `reach` in one piece)
fn bead_count(p: &[[f32; kks_liquid::system::DUMP_FLOATS]], reach: f32) -> usize {
    let n = p.len();
    let mut parent: Vec<usize> = (0..n).collect();
    fn find(parent: &mut [usize], mut a: usize) -> usize {
        while parent[a] != a {
            parent[a] = parent[parent[a]];
            a = parent[a];
        }
        a
    }
    for i in 0..n {
        for j in i + 1..n {
            if (p[i][0] - p[j][0]).powi(2) + (p[i][1] - p[j][1]).powi(2) + (p[i][2] - p[j][2]).powi(2) < reach * reach {
                let (a, b) = (find(&mut parent, i), find(&mut parent, j));
                if a != b {
                    parent[a] = b;
                }
            }
        }
    }
    let mut size = std::collections::HashMap::new();
    for i in 0..n {
        *size.entry(find(&mut parent, i)).or_insert(0usize) += 1;
    }
    size.values().filter(|&&s| s <= 3).count()
}
