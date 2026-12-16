//! The liquid host on WARP (Direct3D 12 in software, on the CPU: the graphics card is never touched) with the debug
//! layer: a floor in a top level, an emitter above it, 90 frames through the C ABI as the bridge drives it (then a thick
//! liquid that asks for 1.5 mm drips onto it and stays in the fine layer). Checks that
//! the debug layer reports no error (root signature, descriptors, resource states, barriers), that the water stays on the
//! floor (what falls through dies at the kill height), that the speeds are sane, and that the memory ledger returns to 0.

use crate::common::*;
use crate::view::*;
use kks_liquid::abi::LqFrame;
use kks_liquid::gpu::counter;
use kks_liquid::state::{MS_COUNT, STAT_COUNT, STAT_FINE_ALIVE, STAT_FINE_STEPS};
use kks_liquid::*;
use windows::core::Interface;
use windows::Win32::Graphics::Direct3D12::*;

pub fn liquid_on_warp() {
    unsafe {
        let mut warp = Warp::new();
        let heap = BridgeHeap::new(&warp.dev);

        // ---- a 10 x 10 m floor at y = 0 (the puddle never reaches its edge; a room mesh: instance mask 0x04), opaque
        let floor: [f32; 18] = [-5.0, 0.0, -5.0, 5.0, 0.0, -5.0, 5.0, 0.0, 5.0, -5.0, 0.0, -5.0, 5.0, 0.0, 5.0, -5.0, 0.0, 5.0];
        let vertices = upload(&warp.dev, as_bytes(&floor));
        let (blas, _blas_scratch) = warp.blas(vertices.GetGPUVirtualAddress(), 6, 12, None);
        let (tlas, _tlas_scratch, _instances) = warp.tlas(&blas, 0, 0x04);
        warp.run();
        let records = buffer(&warp.dev, 256, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ, false); // no records: never read

        // ---- the liquid through the C ABI, as the bridge drives it
        let info = heap.create_info(&warp);
        assert_eq!(lq_abi_version(), ABI_VERSION);
        // the particles' own volumes read back (drops coalesce into columns of the layer: count no longer measures volume)
        std::env::set_var("LIQUID_DUMP", "1");
        assert_eq!(lq_create(&info), 0, "lq_create");
        // the low tier (8 substeps, 2 iterations, a 2048 atlas: lighter on the CPU), debug points on (6: coloured by liquid,
        // the hidden ones drawn too), kill height 0.5 m under the floor: what falls through it dies within a few frames
        let settings: [f32; 18] =
            [1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 6.0, 0.1, 30.0, 200.0, -0.5, 0.05, 0.8, 0.0, 2.0, 1.0, 1.0];
        assert_eq!(lq_settings(settings.as_ptr(), 18), LQ_OK);
        // water from 0.3 m up, 0.2 L/s, 1 m/s down, a 5 degree cone
        let mut emitter = [0.0f32; 16];
        emitter[0] = 1.0;
        emitter[3] = 0.3;
        emitter[6] = -1.0;
        emitter[8] = 0.2;
        emitter[9] = 1.0;
        emitter[10] = 5.0;
        let frames = 90;
        let mut identity = [0.0f32; 16];
        for i in 0..4 {
            identity[i * 5] = 1.0;
        }
        let mut stats = [0i32; STAT_COUNT];
        let mut ms = [0f32; MS_COUNT];
        let mut most_alive = 0;
        for f in 0..frames {
            let rate = if f < 60 { 1 } else { 0 }; // one second of water, then half a second to settle
            assert_eq!(lq_commit(f, f64::from(f) / 60.0, rate, emitter.as_ptr(), 0, std::ptr::null()), 0);
            let frame = LqFrame {
                list: warp.list.as_raw(),
                heap: heap.heap.as_raw(),
                owners: std::ptr::null(),
                tlas: tlas.GetGPUVirtualAddress(),
                records: records.GetGPUVirtualAddress(),
                owner_count: 0,
                record_count: 0,
                slot: (f % 3) as u32,
                frame: f,
                camera: 1,
                depth_readable: 0,
                depth_width: 256,
                depth_height: 256,
                bottom_up: 0,
                view_proj_valid: 1,
                camera_pos: [0.0, 0.5, 1.5],
                view_proj: identity,
                inv_gpu_view_proj: identity,
            };
            assert_eq!(lq_record(&frame), LQ_OK);
            assert_eq!(lq_end_frame(warp.list.as_raw()), LQ_OK);
            warp.run();
            assert_eq!(warp.check(&format!("frame {f}")), 0, "the debug layer reported errors in frame {f}");
            assert_eq!(warp.dev.GetDeviceRemovedReason(), Ok(()));
            assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
            most_alive = most_alive.max(stats[counter::ALIVE]);
            // every landing counted where it landed (design section 48): this floor is not a body (room 0, not closed)
            let landed = stats[counter::LAND_BODY] + stats[counter::LAND_PARTS] + stats[counter::LAND_ROOM] + stats[counter::LAND_PASSED] + stats[counter::LAND_UNKNOWN];
            assert!(landed == stats[counter::ATTACHED_NEW] && stats[counter::LAND_BODY] == 0, "landings {landed} of {} new, {} on a body", stats[counter::ATTACHED_NEW], stats[counter::LAND_BODY]);
            if std::env::var_os("LIQUID_TRACE").is_some() {
                println!(
                    "frame {f}: alive {} emitted {} free {} attached {} hits {} died {} dropped {} fastest {} max cell {} source {}",
                    stats[counter::ALIVE],
                    stats[counter::EMITTED],
                    stats[counter::FREE],
                    stats[counter::ATTACHED],
                    stats[counter::HITS],
                    stats[counter::DIED],
                    stats[counter::DROPPED],
                    stats[counter::FASTEST],
                    stats[counter::MAX_CELL],
                    stats[counter::SOURCE]
                );
            }
            if std::env::var_os("LIQUID_DUMP_PAIRS").is_some() && f % 5 == 0 {
                let p = dump(0);
                let mut stacked = [0u32; 3]; // free-free, free-attached, attached-attached
                for (a, x) in p.iter().enumerate() {
                    for y in p.iter().skip(a + 1) {
                        if (x[0] - y[0]).powi(2) + (x[1] - y[1]).powi(2) + (x[2] - y[2]).powi(2) < 2.5e-9 {
                            stacked[((x[3] == 2.0) as usize) + ((y[3] == 2.0) as usize)] += 1;
                        }
                    }
                }
                println!("frame {f}: {} particles, stacked pairs free-free {} free-attached {} attached-attached {}", p.len(), stacked[0], stacked[1], stacked[2]);
            }
        }
        let alive = stats[counter::ALIVE];
        println!(
            "alive {alive} (most {most_alive}), hits {}, attached {}, free {}, fastest {} mm/s, max cell {}, substeps {}, memory {} KB video, {} KB system",
            stats[counter::HITS],
            stats[counter::ATTACHED],
            stats[counter::FREE],
            stats[counter::FASTEST],
            stats[counter::MAX_CELL],
            stats[counter::COUNT],
            stats[counter::COUNT + 4],
            stats[counter::COUNT + 5]
        );
        println!(
            "liquid GPU time last frame: {:.3} ms (frame start {:.3}, sort {:.3}, solve {:.3}, collisions {:.3}, viscosity {:.3}, atlas {:.3})",
            ms[0], ms[1], ms[2], ms[3], ms[4], ms[5], ms[7]
        );
        // a second of 0.2 L/s at 5 mm spacing: 1600 particles; the floor holds them all (falling through kills them)
        let emitted = 0.2e-3 / (0.005f64 * 0.005 * 0.005);
        assert!(f64::from(alive) > 0.8 * emitted, "{alive} alive of about {emitted:.0} emitted: the floor did not hold them");
        assert!(alive <= most_alive && f64::from(most_alive) < 1.2 * emitted);
        assert!(stats[counter::FASTEST] < 6000, "fastest {} mm/s", stats[counter::FASTEST]);
        assert!((7..=8).contains(&stats[counter::COUNT]), "8 substeps a 60 fps frame (7 when rounding leaves one for the next)");
        let mut w = 0;
        let mut h = 0;
        assert!(!lq_get_debug_view(&mut w, &mut h).is_null() && w == 64 && h == 64, "debug points at a quarter of 256 (low tier)");
        let (mut aw, mut ah, mut enc, mut generation) = (0, 0, 0, 0);
        let atlas = lq_get_atlas(&mut aw, &mut ah, &mut enc, &mut generation);
        assert!(!atlas.is_null() && aw == 2048 && enc == 1, "the low tier's atlas: 2048, 8 bits");

        // LIQUID_IMAGES=<folder>: the settled water's surface from above (60 cm) and from the side, 1920 x 1080, after
        // LIQUID_SETTLE more frames (90: a puddle takes seconds to come to rest)
        let images = std::env::var_os("LIQUID_IMAGES").map(std::path::PathBuf::from);
        let settle: i32 = if images.is_some() { std::env::var("LIQUID_SETTLE").ok().and_then(|s| s.parse().ok()).unwrap_or(90) } else { 0 };
        if let Some(dir) = images {
            let views = [
                ("water_above", Camera::new([0.0, 0.6, 0.0], [0.0, 0.0, 0.0], [0.0, 0.0, -1.0], 1920, 1080)),
                ("water_side", Camera::new([0.0, 0.25, 0.45], [0.0, 0.0, 0.0], [0.0, 1.0, 0.0], 1920, 1080)),
            ];
            for s in 0..settle {
                frame(&mut warp, &heap, &[], records.GetGPUVirtualAddress(), tlas.GetGPUVirtualAddress(), frames + s, &[], &views[0].1);
                if std::env::var_os("LIQUID_DUMP").is_some() && (s + 1) % 30 == 0 {
                    layer_report(&format!("water, {} s after the pour", (s + 31) as f32 / 60.0), &dump(0));
                }
            }
            let mut on = [0.0f32; 23];
            on[..18].copy_from_slice(&settings);
            on[18] = 1.0;
            on[19] = 1.5;
            on[20] = 8192.0;
            on[21] = 1.0;
            on[22] = 1.0;
            assert_eq!(lq_settings(on.as_ptr(), 23), LQ_OK);
            let light = [0.3f32, 1.0, 0.2];
            let l = normalized(light);
            let lights = [l[0], l[1], l[2], 1.0, 1.0, 1.0, 1.0, 0.0, 0.0, 0.0, 0.0, 0.0];
            assert_eq!(lq_set_lights(lights.as_ptr(), 12), LQ_OK);
            for (k, (name, cam)) in views.iter().enumerate() {
                frame(&mut warp, &heap, &[], records.GetGPUVirtualAddress(), tlas.GetGPUVirtualAddress(), frames + settle + k as i32, &[], cam);
                let (_, _, a, b) = read_surface(&warp);
                write_images(&dir, name, cam, &a, &b, &floor_behind(cam.eye), light, &[WATER, MILK]);
            }
            assert_eq!(lq_settings(settings.as_ptr(), 18), LQ_OK);
        }
        let frames = frames + 2 + settle;

        // the wetness atlas released (one frame with it off) and made again (three frames), as the film check does
        // between its runs; the device must stay
        let mut again = settings;
        for f in frames..frames + 4 {
            again[16] = if f == frames { 0.0 } else { 1.0 };
            assert_eq!(lq_settings(again.as_ptr(), 18), LQ_OK);
            assert_eq!(lq_commit(f, f64::from(f) / 60.0, 0, emitter.as_ptr(), 0, std::ptr::null()), 0);
            let frame = LqFrame {
                list: warp.list.as_raw(),
                heap: heap.heap.as_raw(),
                owners: std::ptr::null(),
                tlas: tlas.GetGPUVirtualAddress(),
                records: records.GetGPUVirtualAddress(),
                owner_count: 0,
                record_count: 0,
                slot: (f % 3) as u32,
                frame: f,
                camera: 1,
                depth_readable: 0,
                depth_width: 256,
                depth_height: 256,
                bottom_up: 0,
                view_proj_valid: 1,
                camera_pos: [0.0, 0.5, 1.5],
                view_proj: identity,
                inv_gpu_view_proj: identity,
            };
            assert_eq!(lq_record(&frame), LQ_OK);
            assert_eq!(lq_end_frame(warp.list.as_raw()), LQ_OK);
            warp.run(); // panics with DRED's report if the device is lost
            assert_eq!(warp.check(&format!("frame {f} (atlas {})", if f == frames { "off" } else { "on again" })), 0);
        }
        println!("the atlas released and made again: the device stayed");

        // ---- the fine layer (docs/liquid, the design, section 16): a thick liquid that asks for 1.5 mm drips onto the floor,
        // 5 mL/s for a second from 15 cm up, then half a second to settle: about 1480 particles of 3.4 uL, all in the fine
        // layer (none in the coarse one), at two substeps per coarse one
        let mut syrup: [f32; 16] = [1420.0, 10.0, 10.0, 0.0, 1.0, 0.05, 0.05, 0.0, 50.0, 0.2, 0.9, 0.55, 0.1, 0.0, 0.005, 1.5];
        // LIQUID_FINE_MU: another viscosity (Pa s) for the dripping liquid (to see what the implicit viscosity costs)
        if let Some(mu) = std::env::var("LIQUID_FINE_MU").ok().and_then(|m| m.parse::<f32>().ok()) {
            syrup[1] = mu;
            syrup[2] = mu;
        }
        assert_eq!(lq_set_type(1, syrup.as_ptr(), 16), LQ_OK);
        let mut fine_settings = [0.0f32; 21];
        fine_settings[..18].copy_from_slice(&settings);
        fine_settings[18] = 1.0; // the films flow
        fine_settings[19] = 1.5; // the fine layer's spacing (mm)
        fine_settings[20] = 8192.0;
        assert_eq!(lq_settings(fine_settings.as_ptr(), 21), LQ_OK);
        assert_eq!(lq_clear(), LQ_OK);
        let mut drip = [0.0f32; 16];
        drip[0] = 2.0;
        drip[1] = 1.0; // the type that asks for 1.5 mm
        drip[3] = 0.15;
        drip[6] = -1.0;
        drip[8] = 0.005;
        drip[9] = 0.3;
        let start = frames + 4;
        let mut most_fine = 0;
        for f in start..start + 90 {
            let rate = if f < start + 60 { 1 } else { 0 };
            assert_eq!(lq_commit(f, f64::from(f) / 60.0, rate, drip.as_ptr(), 0, std::ptr::null()), 0);
            let frame = LqFrame {
                list: warp.list.as_raw(),
                heap: heap.heap.as_raw(),
                owners: std::ptr::null(),
                tlas: tlas.GetGPUVirtualAddress(),
                records: records.GetGPUVirtualAddress(),
                owner_count: 0,
                record_count: 0,
                slot: (f % 3) as u32,
                frame: f,
                camera: 1,
                depth_readable: 0,
                depth_width: 256,
                depth_height: 256,
                bottom_up: 0,
                view_proj_valid: 1,
                camera_pos: [0.0, 0.5, 1.5],
                view_proj: identity,
                inv_gpu_view_proj: identity,
            };
            assert_eq!(lq_record(&frame), LQ_OK);
            assert_eq!(lq_end_frame(warp.list.as_raw()), LQ_OK);
            warp.run();
            assert_eq!(warp.check(&format!("frame {f} (fine layer)")), 0, "the debug layer reported errors in frame {f}");
            assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
            most_fine = most_fine.max(stats[STAT_FINE_ALIVE]);
            if std::env::var_os("LIQUID_TRACE").is_some() {
                println!(
                    "frame {f}: alive {} (fine {}), attached {}, hits {}, died {}, substeps {} / fine {}, fine layer {:.3} ms",
                    stats[counter::ALIVE],
                    stats[STAT_FINE_ALIVE],
                    stats[counter::ATTACHED],
                    stats[counter::HITS],
                    stats[counter::DIED],
                    stats[counter::COUNT],
                    stats[STAT_FINE_STEPS],
                    ms[8]
                );
            }
        }
        let fine = stats[STAT_FINE_ALIVE];
        let expected = 0.005e-3 / (0.0015f64 * 0.0015 * 0.0015);
        if std::env::var_os("LIQUID_DUMP").is_some() {
            layer_report("fine syrup", &dump(1));
        }
        println!(
            "fine layer: alive {fine} (most {most_fine}, about {expected:.0} emitted), all alive {}, attached {}, substeps {} (coarse {}), {:.3} ms of {:.3}",
            stats[counter::ALIVE],
            stats[counter::ATTACHED],
            stats[STAT_FINE_STEPS],
            stats[counter::COUNT],
            ms[8],
            ms[0]
        );
        // the liquid kept, as volume (1.5 mm particles' worth): drops coalescing into the layer's columns make fewer, heavier ones
        let kept: f64 = dump(1).iter().map(|q| f64::from(q[4])).sum::<f64>() / (1420.0 * 0.0015f64.powi(3));
        println!("fine layer: {kept:.0} particles' worth of volume in {fine} particles");
        assert!(kept > 0.8 * expected && f64::from(most_fine) < 1.2 * expected, "{kept:.0} particles' worth of about {expected:.0}");
        assert_eq!(stats[counter::ALIVE], fine, "the thick liquid went into the coarse layer");
        // the coarse layer is idle (nothing in it): its substeps are not counted. 1.5 mm runs two per coarse one (14 - 16 a frame)
        // while it has free particles with liquid round them; the syrup lying on the floor, none: the coarse rate, 7 - 8 a frame
        // (design section 37)
        let free = stats[counter::FREE_TOUCHING];
        let steps = stats[STAT_FINE_STEPS];
        assert!(if free > 0 { (14..=16).contains(&steps) } else { (7..=8).contains(&steps) }, "1.5 mm with {free} free particles: {steps} fine substeps");
        let log = LOG.lock().unwrap().clone();
        assert!(log.iter().all(|l| !l.contains("failed") && !l.contains("internal error")), "{log:?}");

        // ---- off: everything released, the ledger back to 0
        assert_eq!(lq_destroy(), LQ_OK);
        assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 0);
        assert_eq!(ledger(0), 0, "video memory left in the ledger");
        assert_eq!(ledger(1), 0, "system memory left in the ledger");
        assert_eq!(warp.check("after destroy"), 0);
    }
}
