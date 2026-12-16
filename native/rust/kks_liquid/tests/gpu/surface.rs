//! P2, the liquid's surface (docs/liquid, the design, section 15): a thick liquid in the fine layer drips onto a floor and
//! lies there in attached drops (the surface off while it falls). Then a key frame with the surface on, a camera 15 cm above
//! looking straight down: the surface the liquid writes for Unity must keep the liquid's volume (the chords through the
//! particles' shapes, summed per texel, times the texels' cross-sections at their distance: the particles' volume), and its
//! shadow rays must find that a light from above reaches the liquid and a light from under the floor does not. No debug
//! layer error. LIQUID_IMAGES=<folder>: the key frames at 1920 x 1080, and one more from the side, as PNGs.

use crate::common::*;
use crate::view::*;
use kks_liquid::gpu::counter;
use kks_liquid::state::{MS_COUNT, STAT_COUNT, STAT_FINE_ALIVE};
use kks_liquid::*;

const FLOOR: i32 = 91;

pub fn surface_keeps_the_volume() {
    unsafe {
        let mut warp = Warp::new();
        let heap = BridgeHeap::new(&warp.dev);
        // a 10 x 10 m floor at y = 0 in the bridge's tables (a room mesh, instance mask 0x04): attached drops take its normal
        let positions = vec![-5.0, 0.0, -5.0, 5.0, 0.0, -5.0, 5.0, 0.0, 5.0, -5.0, 0.0, 5.0];
        let uvs = vec![0.0, 0.0, 1.0, 0.0, 1.0, 1.0, 0.0, 1.0];
        let floor = Mesh::new(&warp, &heap, 0, positions, [0.0, 1.0, 0.0], vec![0, 1, 2, 0, 2, 3], uvs);
        let (blas, _blas_scratch) = warp.blas(floor.gpu_positions.GetGPUVirtualAddress(), 4, 12, Some((floor.gpu_indices.GetGPUVirtualAddress(), 6)));
        let (tlas, _tlas_scratch, _instances) = warp.tlas(&blas, 0, 0x04);
        warp.run();
        let (tlas, records) = (tlas.GetGPUVirtualAddress(), floor.record.GetGPUVirtualAddress());
        let owners = [floor.owner(FLOOR, 0)];
        // the particles' own volumes read back (drops coalesce into columns of the layer: a particle is no longer d^3)
        std::env::set_var("LIQUID_DUMP", "1");
        assert_eq!(lq_create(&heap.create_info(&warp)), LQ_OK);
        // the low tier; the fine layer at 1.5 mm; the liquid's surface off while the liquid falls, on at the key frames at
        // the depth's size
        let mut settings = [0.0f32; 23];
        settings[..18].copy_from_slice(&[1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 30.0, 200.0, -0.5, 0.05, 0.8, 0.0, 2.0, 1.0, 1.0]);
        settings[18] = 1.0;
        settings[19] = 1.5;
        settings[20] = 8192.0;
        settings[21] = 0.0;
        settings[22] = 1.0;
        assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
        let syrup: [f32; 16] = [1420.0, 10.0, 10.0, 0.0, 1.0, 0.05, 0.05, 0.0, 50.0, 0.2, 0.9, 0.55, 0.1, 0.0, 0.005, 1.5];
        assert_eq!(lq_set_type(1, syrup.as_ptr(), 16), LQ_OK);
        // two directional lights: from above (reaches the liquid), from under the floor (the floor is in its way)
        let mut lights = [0.0f32; 24];
        lights[..4].copy_from_slice(&[0.0, 1.0, 0.0, 1.0]);
        lights[4..8].copy_from_slice(&[1.0, 1.0, 1.0, 0.0]);
        lights[12..16].copy_from_slice(&[0.0, -1.0, 0.0, 1.0]);
        lights[16..20].copy_from_slice(&[1.0, 1.0, 1.0, 0.0]);
        assert_eq!(lq_set_lights(lights.as_ptr(), 24), LQ_OK);

        // 2 mL/s for half a second from 5 cm up, then half a second to settle
        let mut drip = [0.0f32; 16];
        drip[0] = 3.0;
        drip[1] = 1.0;
        drip[3] = 0.05;
        drip[6] = -1.0;
        drip[8] = 0.002;
        drip[9] = 0.2;
        let images = std::env::var_os("LIQUID_IMAGES").map(std::path::PathBuf::from);
        let (width, height) = if images.is_some() { (1920, 1080) } else { (256, 256) };
        let above = Camera::new([0.0, 0.15, 0.0], [0.0, 0.0, 0.0], [0.0, 0.0, -1.0], width, height);
        for f in 0..60 {
            frame(&mut warp, &heap, &owners, records, tlas, f, if f < 30 { &drip } else { &[] }, &above);
        }

        // ---- the key frame, the surface on
        settings[21] = 1.0;
        assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
        frame(&mut warp, &heap, &owners, records, tlas, 60, &[], &above);
        let mut stats = [0i32; STAT_COUNT];
        let mut ms = [0f32; MS_COUNT];
        assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
        let (w, h, a, b) = read_surface(&warp);
        assert_eq!((w, h), (width, height), "the surface at the depth's size (Surface resolution 1)");
        let (mut volume, mut covered, mut lit_above, mut lit_below) = (0.0f64, 0u32, 0u32, 0u32);
        let mut thickest = 0.0f32;
        for y in 0..h {
            for x in 0..w {
                let at = (y * w + x) as usize;
                if b[at][3] & 1 == 0 {
                    continue;
                }
                covered += 1;
                volume += f64::from(a[at][3] * 1e-3) * f64::from(above.texel_area(x, y, a[at][2]));
                thickest = thickest.max(a[at][3]);
                lit_above += u32::from(b[at][0] & 15 == 15);
                lit_below += u32::from(b[at][0] >> 4 != 0);
            }
        }
        let alive = stats[counter::ALIVE];
        let particles: f64 = dump(1).iter().map(|q| f64::from(q[4]) / 1420.0).sum();
        println!(
            "surface ({w} x {h}): {covered} texels, liquid {:.3} mL on screen of {:.3} mL in {alive} particles ({} fine, {} attached); thickest {thickest:.2} mm; light from above reaches {lit_above}, from below {lit_below}; GPU {:.3} ms",
            volume * 1e6,
            particles * 1e6,
            stats[STAT_FINE_ALIVE],
            stats[counter::ATTACHED],
            ms[0]
        );
        // about 1 mL (296 particles' worth; drops coalesce into the layer's columns, so fewer particles hold it: since the
        // drip falls together, design section 40, they land on one spot and some 40 hold it, before some 170 spread by the
        // drip's spray)
        assert!(particles > 0.85e-6 && alive > 10 && stats[STAT_FINE_ALIVE] == alive, "{alive} particles, {:.3} mL", particles * 1e6);
        assert!(covered > 50, "{covered} texels covered");
        let kept = volume / particles;
        assert!((0.85..1.15).contains(&kept), "the surface holds {kept:.3} of the particles' volume");
        assert!(lit_above as f64 > 0.95 * f64::from(covered) && lit_below == 0, "shadow rays: {lit_above} / {lit_below} of {covered}");
        if let Some(dir) = images {
            write_images(&dir, "above", &above, &a, &b, &floor_behind(above.eye), [0.0, 1.0, 0.0], &[SYRUP, MILK]);
            // one more key frame from the side, 45 degrees down from 10 cm away
            let side = Camera::new([0.0, 0.07, 0.07], [0.0, 0.0, 0.0], [0.0, 1.0, 0.0], width, height);
            frame(&mut warp, &heap, &owners, records, tlas, 61, &[], &side);
            let (_, _, a, b) = read_surface(&warp);
            write_images(&dir, "side", &side, &a, &b, &floor_behind(side.eye), [0.0, 1.0, 0.0], &[SYRUP, MILK]);
        }
        assert_eq!(lq_destroy(), LQ_OK);
        assert_eq!(ledger(0), 0, "video memory left in the ledger");
        assert_eq!(ledger(1), 0, "system memory left in the ledger");
        assert_eq!(warp.check("after destroy"), 0);
    }
}
