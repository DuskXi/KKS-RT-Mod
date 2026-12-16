//! LIQUID_ONLY=seam (design section 49): a 20 x 20 cm floor of two quads that meet along a seam in 3D, each its own uv
//! island with a gap between them and round them (a body's mesh is like this: its uv islands meet at seams, the neck's). Film
//! put over the whole rectangle (100 um) stays only where a surface is: the islands' texels hold it, the ledger counts the
//! surface's 0.04 m2 of it (4 mL; 3.7 as the packer takes a texel's area: islands filling 0.7 of a rectangle, these 0.64),
//! not the rectangle's (5.7); the gutter within two texels of an island holds copies of its edge (for the shaders' bilinear
//! filtering: no dry line along the seam), further out nothing.

use crate::common::*;
use kks_liquid::abi::LqFrame;
use kks_liquid::state::{STAT_COUNT, STAT_VOL_FILM};
use windows::core::Interface;
use kks_liquid::*;

const MESH: i32 = 91;
// the islands in uv: (u0, u1), the same v range for both
const LEFT: (f32, f32) = (0.05, 0.45);
const RIGHT: (f32, f32) = (0.55, 0.95);
const V: (f32, f32) = (0.1, 0.9);

pub fn film_stays_on_the_islands() {
    unsafe {
        let mut warp = Warp::new();
        let heap = BridgeHeap::new(&warp.dev);
        // two quads on y = 0, x in [-0.1, 0] and [0, 0.1], z in [-0.1, 0.1]; each its own vertices (a uv seam along x = 0)
        let positions = vec![
            -0.1, 0.0, -0.1, 0.0, 0.0, -0.1, 0.0, 0.0, 0.1, -0.1, 0.0, 0.1, // left
            0.0, 0.0, -0.1, 0.1, 0.0, -0.1, 0.1, 0.0, 0.1, 0.0, 0.0, 0.1, // right
        ];
        let uvs = vec![
            LEFT.0, V.0, LEFT.1, V.0, LEFT.1, V.1, LEFT.0, V.1, //
            RIGHT.0, V.0, RIGHT.1, V.0, RIGHT.1, V.1, RIGHT.0, V.1,
        ];
        let indices = vec![0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6];
        let mesh = Mesh::new(&warp, &heap, 0, positions, [0.0, 1.0, 0.0], indices, uvs);
        let (blas, _blas_scratch) = warp.blas(mesh.gpu_positions.GetGPUVirtualAddress(), 8, 12, Some((mesh.gpu_indices.GetGPUVirtualAddress(), 12)));
        let (tlas, _tlas_scratch, _instances) = warp.tlas(&blas, 0, 0x04);
        warp.run();
        assert_eq!(lq_create(&heap.create_info(&warp)), LQ_OK);
        // the low tier (a 2048 atlas, 8 bits), no debug points, the films flowing
        let mut settings: [f32; 19] =
            [1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 30.0, 200.0, -50.0, 0.05, 0.8, 0.0, 2.0, 1.0, 1.0, 1.0];
        assert_eq!(lq_settings(settings.as_ptr(), 19), LQ_OK);
        // skin-like (advancing 80, receding 50 degrees): a 100 um film on a level floor stays as it is
        let wetting = [80.0f32, 50.0, 0.0, 0.0];
        let owners = [mesh.owner(MESH, 0)];
        let identity = {
            let mut m = [0.0f32; 16];
            for i in 0..4 {
                m[i * 5] = 1.0;
            }
            m
        };
        let frames = 20;
        for f in 0..=frames {
            if f == 1 {
                settings[16] = 1.0;
                assert_eq!(lq_settings(settings.as_ptr(), 19), LQ_OK);
                assert_eq!(lq_set_wetting(0, wetting.as_ptr(), 4), LQ_OK);
                assert_eq!(lq_deposit_surface(MESH, 0.0, 0.0, 1.0, 1.0, 100.0, 0.0), LQ_OK);
            }
            assert_eq!(lq_commit(f, f64::from(f) / 60.0, 0, std::ptr::null(), 0, std::ptr::null()), LQ_OK);
            let frame = LqFrame {
                list: warp.list.as_raw(),
                heap: heap.heap.as_raw(),
                owners: owners.as_ptr(),
                tlas: tlas.GetGPUVirtualAddress(),
                records: mesh.record.GetGPUVirtualAddress(),
                owner_count: 1,
                record_count: 1,
                slot: (f % 3) as u32,
                frame: f,
                camera: 1,
                depth_readable: 0,
                depth_width: 0,
                depth_height: 0,
                bottom_up: 0,
                view_proj_valid: 0,
                camera_pos: [0.0, 0.5, 0.5],
                view_proj: identity,
                inv_gpu_view_proj: identity,
            };
            assert_eq!(lq_record(&frame), LQ_OK);
            assert_eq!(lq_end_frame(warp.list.as_raw()), LQ_OK);
            warp.run();
            assert_eq!(warp.check(&format!("seam frame {f}")), 0, "the debug layer reported errors in frame {f}");
        }
        // the texels of the rectangle: on an island (their centre's uv inside it), in the gutter within two texels of one, or
        // further out
        let (size, all) = read_atlas_all(&warp);
        let (_, types) = read_atlas_types(&warp);
        let (x0, y0, w, h) = rect_of(MESH, size).expect("the mesh has a rectangle");
        // the clear film's liquid (design section 50): water's (type 0 + 1) where the film is, copied with it, none further out
        let mut typed = [0usize; 3];
        let mut untyped = [0usize; 3];
        let gap = |c: f32, lo: f32, hi: f32, n: u32| ((lo - c).max(c - hi).max(0.0) * n as f32).ceil() as i32;
        let (mut island, mut near, mut far) = (Vec::new(), Vec::new(), Vec::new());
        for ty in y0..y0 + h {
            for tx in x0..x0 + w {
                let u = (tx - x0) as f32 + 0.5;
                let v = (ty - y0) as f32 + 0.5;
                let (u, v) = (u / w as f32, v / h as f32);
                let film = all[(ty * size + tx) as usize][0];
                let water = types[(ty * size + tx) as usize][0] == 1;
                let dv = gap(v, V.0, V.1, h);
                let d = [LEFT, RIGHT].iter().map(|i| gap(u, i.0, i.1, w).max(dv)).min().unwrap();
                let class = if d == 0 { 0 } else if d <= 1 { 1 } else if d >= 4 { 2 } else { 3 };
                if class < 3 {
                    if water {
                        typed[class] += 1;
                    } else {
                        untyped[class] += 1;
                    }
                }
                if d == 0 {
                    island.push(film);
                } else if d <= 1 {
                    near.push(film); // one texel out: always within the gutter's two (a texel's centre may sit on the line)
                } else if d >= 4 {
                    far.push(film);
                }
            }
        }
        let mean = |v: &Vec<f32>| v.iter().map(|&x| f64::from(x)).sum::<f64>() / v.len().max(1) as f64;
        let mut stats = [0i32; STAT_COUNT];
        assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, std::ptr::null_mut(), 0), 1);
        let film_ul = f64::from(stats[STAT_VOL_FILM]);
        println!(
            "seam: island texels {} at {:.1} um, gutter texels next to them {} at {:.1} um, further out {} at {:.2} um; the ledger's film {:.0} uL (100 um over 0.04 m2: 4000)",
            island.len(),
            mean(&island),
            near.len(),
            mean(&near),
            far.len(),
            mean(&far),
            film_ul
        );
        assert!(island.len() > 1000 && (90.0..110.0).contains(&mean(&island)), "the islands hold {:.1} um", mean(&island));
        assert!(!near.is_empty() && (90.0..110.0).contains(&mean(&near)), "the gutter next to them holds {:.1} um (copies of their edge)", mean(&near));
        assert!(!far.is_empty() && far.iter().all(|&x| x == 0.0), "liquid in the gutter far from the islands: {:.2} um", mean(&far));
        // 4000 uL, 3700 as the packer takes a texel's area (design section 49); the whole rectangle's would be 5700
        assert!((3500.0..4400.0).contains(&film_ul), "the ledger's film {film_ul:.0} uL: the surface holds 4000");
        println!(
            "seam: the clear film's liquid water on {} of {} island texels, {} of {} next to them, {} of {} further out",
            typed[0],
            typed[0] + untyped[0],
            typed[1],
            typed[1] + untyped[1],
            typed[2],
            typed[2] + untyped[2]
        );
        assert!(untyped[0] == 0 && untyped[1] == 0 && typed[2] == 0, "the films' liquid: {typed:?} water, {untyped:?} not");
        assert_eq!(lq_destroy(), LQ_OK);
        assert_eq!(warp.check("after destroy"), 0);
    }
}
