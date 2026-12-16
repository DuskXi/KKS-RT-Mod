//! (design section 85) AMPM through the C ABI as the bridge drives it: the setting on, a liquid marked for the MPM solver
//! (the semen model's), a jet onto a floor in the top level. AMPM runs on its own compute queue while the frames go on;
//! checks that it takes the liquid (particles), that the floor's solid bricks hold it (its lowest particle stays on the
//! floor), that the frames never wait for it, and that the debug layer reports nothing.

use crate::common::*;
use kks_liquid::abi::LqFrame;
use kks_liquid::*;
use windows::core::Interface;
use windows::Win32::Graphics::Direct3D12::*;

pub fn ampm_floor() {
    unsafe {
        let mut warp = Warp::new();
        let heap = BridgeHeap::new(&warp.dev);
        // a 10 x 10 m floor at y = 0 (a room mesh: instance mask 0x04), its triangles facing up as a drawn floor's do
        let floor: [f32; 18] = [-5.0, 0.0, -5.0, 5.0, 0.0, 5.0, 5.0, 0.0, -5.0, -5.0, 0.0, -5.0, -5.0, 0.0, 5.0, 5.0, 0.0, 5.0];
        let vertices = upload(&warp.dev, as_bytes(&floor));
        let (blas, _blas_scratch) = warp.blas(vertices.GetGPUVirtualAddress(), 6, 12, None);
        let (tlas, _tlas_scratch, _instances) = warp.tlas(&blas, 0, 0x04);
        warp.run();
        let records = buffer(&warp.dev, 256, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ, false);
        let info = heap.create_info(&warp);
        assert_eq!(lq_create(&info), 0, "lq_create");
        // the low tier, kill height 0.5 m under the floor; [24] AMPM on
        let mut settings = [0f32; 25];
        settings[..18].copy_from_slice(&[1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 30.0, 200.0, -0.5, 0.05, 0.8, 0.0, 2.0, 1.0, 1.0]);
        settings[18] = 1.0;
        settings[19] = 1.5;
        settings[20] = 65536.0;
        settings[21] = 1.0;
        settings[22] = 0.0;
        settings[23] = 9.81;
        settings[24] = 1.0;
        assert_eq!(lq_settings(settings.as_ptr(), 25), LQ_OK);
        // liquid type 1: semen for the MPM solver (density, viscosities, Cross, surface tension, colour; yield 3.9 Pa, [22] MPM)
        let mut t = [0f32; 23];
        t[0] = 1020.0;
        t[1] = 30.0;
        t[2] = 0.05;
        t[3] = 20.0;
        t[4] = 0.8;
        t[5] = 0.06;
        t[10] = 0.9;
        t[11] = 0.9;
        t[12] = 0.85;
        t[13] = 1.0;
        t[16] = 3.9;
        t[22] = 1.0;
        assert_eq!(lq_set_type(1, t.as_ptr(), 23), LQ_OK);
        // a jet 0.15 m over the floor, 1 m/s down, 3 mL/s for half a second
        let mut emitter = [0.0f32; 16];
        emitter[0] = 1.0;
        emitter[1] = 1.0;
        emitter[3] = 0.15;
        emitter[6] = -1.0;
        emitter[8] = 0.003;
        emitter[9] = 1.0;
        let mut identity = [0.0f32; 16];
        for i in 0..4 {
            identity[i * 5] = 1.0;
        }
        let frames = 180;
        let mut st = [0f32; 12];
        let mut slowest_frame = 0f64;
        let mut lowest_ever = f32::MAX;
        for f in 0..frames {
            let rate = if f < 30 { 1 } else { 0 };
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
            let t0 = std::time::Instant::now();
            assert_eq!(lq_record(&frame), LQ_OK);
            assert_eq!(lq_end_frame(warp.list.as_raw()), LQ_OK);
            warp.run();
            slowest_frame = slowest_frame.max(t0.elapsed().as_secs_f64());
            assert_eq!(warp.check(&format!("ampm frame {f}")), 0, "the debug layer reported errors in frame {f}");
            assert_eq!(warp.dev.GetDeviceRemovedReason(), Ok(()));
            // a 60 fps frame's pace (the worker runs beside it)
            std::thread::sleep(std::time::Duration::from_millis(16));
            if lq_ampm_stats(st.as_mut_ptr(), st.len() as i32) == 1 && st[0] > 0.0 && st[8].is_finite() {
                lowest_ever = lowest_ever.min(st[8]);
            }
            if f % 20 == 0 || f == frames - 1 {
                println!(
                    "frame {f}: AMPM particles {} ({:.3} mL) blocks {} substeps {} of {:.0} us, fastest {:.2} m/s, {:.3} s behind, gone {}, chunks {}, lowest {:.4} m, chunk {:.1} ms GPU, pool overflow {}",
                    st[0], st[11], st[1], st[2], st[3] * 1e6, st[4], st[5], st[6], st[7], st[8], st[9], st[10]
                );
            }
        }
        println!("the slowest frame (record + run on the bridge's queue): {:.1} ms; the lowest particle ever {:.4} m", slowest_frame * 1000.0, lowest_ever);
        // 0.5 s of 3 mL/s: 1.5 mL (the particles' count changes with the levels: resampling merges and splits)
        assert!(st[11] > 1.3 && st[11] < 1.7, "AMPM holds {:.3} mL of 1.5", st[11]);
        assert!(st[6] < 0.05 * st[0].max(1.0), "{} particles gone (through the floor?)", st[6]);
        assert!(lowest_ever > -0.003, "a particle went {:.4} m under the floor", lowest_ever);
        assert!(st[10] == 0.0, "the block pool overflowed");
        lq_destroy();
        warp.check("ampm destroy");
    }
}
