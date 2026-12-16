//! LIQUID_ONLY=soak (design section 58): a liquid soaks into cloth at its own rate. A floor of cotton (capacity 0.35 L/m2,
//! water's sorptivity 2.0 mm/sqrt(s)), 2 mL let onto it from 5 cm, 5 s, twice: water, then semen (its gel 30 Pa s at rest,
//! 0.055 N/m). Lucas-Washburn in the same pores: S_semen = S_water sqrt(gamma_s / gamma_w x mu_w / mu_s) = 0.01 mm/sqrt(s),
//! some 22 um deep in 5 s under it: water fills the cloth under it to its capacity, semen stands on it, a few hundredths of a
//! millilitre soaked in (the ledger's "soaked up").

use crate::common::*;
use crate::view::*;
use kks_liquid::state::{MS_COUNT, STAT_COUNT, STAT_VOL_EMITTED, STAT_VOL_SOAKED};
use kks_liquid::*;

const FLOOR: i32 = 96;

pub fn semen_stands_on_cotton() {
    unsafe {
        let mut warp = Warp::new();
        let heap = BridgeHeap::new(&warp.dev);
        let f = 0.5f32;
        let floor = Mesh::new(&warp, &heap, 0, vec![-f, 0.0, -f, f, 0.0, -f, f, 0.0, f, -f, 0.0, f], [0.0, 1.0, 0.0], vec![0, 2, 1, 0, 3, 2], vec![0.0, 0.0, 1.0, 0.0, 1.0, 1.0, 0.0, 1.0]);
        let (blas, _scratch) = warp.blas(floor.gpu_positions.GetGPUVirtualAddress(), 4, 12, Some((floor.gpu_indices.GetGPUVirtualAddress(), 6)));
        let (tlas, _tscratch, _instances) = warp.tlas(&blas, 0, 0x04);
        warp.run();
        let (tlas, records) = (tlas.GetGPUVirtualAddress(), floor.record.GetGPUVirtualAddress());
        let owners = [floor.owner(FLOOR, 0)];
        std::env::set_var("LIQUID_DUMP", "1");
        assert_eq!(lq_create(&heap.create_info(&warp)), LQ_OK);
        let mut settings = [0.0f32; 23];
        settings[..18].copy_from_slice(&[1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 30.0, 200.0, -50.0, 0.05, 0.8, 0.0, 2.0, 1.0, 1.0]);
        settings[18] = 1.0;
        settings[19] = 1.5;
        settings[20] = 65536.0;
        settings[22] = 1.0;
        assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
        // cotton: advancing 60, receding 30 degrees, 0.35 L/m2, water's sorptivity 2.0 mm/sqrt(s), drying slowly
        let cotton = [60.0f32, 30.0, 0.35, 2.0, 0.05, 0.5, 1.0, 0.0];
        assert_eq!(lq_set_wetting(0, cotton.as_ptr(), 8), LQ_OK);
        let water: [f32; 16] = [998.0, 0.001, 0.001, 0.0, 1.0, 0.0728, 0.01, 0.0, 50.0, 0.2, 0.3, 0.6, 1.0, 0.0, 0.05, 1.5];
        let semen: [f32; 18] = [1030.0, 30.0, 0.05, 20.0, 0.8, 0.055, 0.01, 0.0, 80.0, 0.05, 0.92, 0.92, 0.86, 1.0, 0.08, 1.5, 3.9, 0.055];
        let cam = Camera::new([0.0, 0.3, -0.3], [0.0, 0.0, 0.0], [0.0, 1.0, 0.0], 256, 256);
        let fps = test_fps().round() as i32;
        let mut soaked = [0.0f64; 2];
        let mut f = 0;
        for (run, name) in ["water", "semen"].iter().enumerate() {
            // a fresh start: the particles cleared, the atlas released for a frame (what the cloth soaked up with it) and made
            // anew
            assert_eq!(lq_clear(), LQ_OK);
            settings[16] = 0.0;
            assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
            frame(&mut warp, &heap, &owners, records, tlas, f, &[], &cam);
            f += 1;
            settings[16] = 1.0;
            assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
            assert_eq!(lq_set_wetting(0, cotton.as_ptr(), 8), LQ_OK);
            if run == 0 {
                assert_eq!(lq_set_type(1, water.as_ptr(), 16), LQ_OK);
            } else {
                assert_eq!(lq_set_type(1, semen.as_ptr(), 18), LQ_OK);
            }
            let mut stats = [0i32; STAT_COUNT];
            let mut ms = [0f32; MS_COUNT];
            let (mut emitted, mut taken) = (0i32, 0i32);
            for k in 0..5 * fps {
                // 2 mL: 4 mL/s for 0.5 s of simulated time, 0.2 m/s down from 5 cm
                let mut e = [0.0f32; 16];
                e[0] = 11.0 + run as f32;
                e[1] = 1.0;
                e[2..5].copy_from_slice(&[0.0, 0.05, 0.0]);
                e[5..8].copy_from_slice(&[0.0, -1.0, 0.0]);
                e[8] = 0.004;
                e[9] = 0.2;
                e[14] = 1.5;
                e[15] = 0.5;
                frame(&mut warp, &heap, &owners, records, tlas, f, &e, &cam);
                f += 1;
                assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
                emitted = emitted.max(stats[STAT_VOL_EMITTED]);
                taken = stats[STAT_VOL_SOAKED];
                let _ = k;
            }
            soaked[run] = f64::from(taken) * 1e-3; // uL -> mL
            println!("soak, {name}: {:.3} mL let out, {:.3} mL soaked into the cotton after 5 s", f64::from(emitted) * 1e-3, soaked[run]);
        }
        // water fills the cotton under it (its capacity over the puddle's area: some tenths of a millilitre); semen, 170 times
        // slower (S 0.01 mm/sqrt(s): some 22 um in 5 s over a few cm2), a few hundredths
        assert!(soaked[0] > 0.1, "water soaked only {:.3} mL into cotton", soaked[0]);
        assert!(soaked[1] < 0.1 * soaked[0], "semen soaked {:.3} mL, water {:.3}", soaked[1], soaked[0]);
        assert_eq!(lq_destroy(), LQ_OK);
        assert_eq!(warp.check("after destroy"), 0);
    }
}
