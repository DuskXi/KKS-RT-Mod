//! (design section 85) AMPM onto a closed body, as the game's semen test drives it (2026-11-13, the bot's first run with
//! [Liquid] Adaptive MPM for semen on: 14 mL simulated, none of it seen on the belly, its lowest particle on the floor
//! under her). body.rs' closed box (a character's mesh, flagged closed, inside a character's box) over a floor; a gel
//! (the semen's elastic network, no MPM flag: AMPM takes it for its network) shot down at the box's top from 15 cm, 4 mL/s
//! at 1.5 m/s for half a second (the bot's test jet). Checks after the liquid settles: it lies on the box's top (its lowest
//! particle no lower than the top), its volume is there, and the liquid's surface shows it (the texels' chords times their
//! cross-sections against the snapshot's volume). LIQUID_FPS=21: the game's frame rate in that run (the frames' pace
//! here too). LIQUID_IMAGES=<folder>: the last frame's surface as PNGs.

use crate::body::{scene, BODY, HI};
use crate::common::*;
use crate::view::*;
use kks_liquid::*;

/// Two paces, each in step with the clock: the game's rate in that run (LIQUID_FPS), then 60 frames a second (a frame as
/// short as AMPM's chunk: frames recorded while it still runs, the 2026-11-13 run drew no liquid and built no bricks in
/// most of those)
pub fn ampm_body() {
    let mut failed = run(false);
    // the frames' game time follows LIQUID_FPS (frame_boxes): 60 for the second, the given one back after it
    let given = std::env::var("LIQUID_FPS").ok();
    std::env::set_var("LIQUID_FPS", "60");
    failed.extend(run(true));
    match given {
        Some(v) => std::env::set_var("LIQUID_FPS", v),
        None => std::env::remove_var("LIQUID_FPS"),
    }
    assert!(failed.is_empty(), "ampm body: {}", failed.join("; "));
}

fn run(unpaced: bool) -> Vec<String> {
    let pace = if unpaced { "60 fps" } else { "paced" };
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
        assert_eq!(lq_set_mesh(BODY, 1, -1), LQ_OK); // a closed mesh
        // the low tier, kill height 0.5 m under the floor, the liquid's surface on at the depth's size; [24] AMPM on
        let mut settings = [0f32; 25];
        settings[..18].copy_from_slice(&[1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 30.0, 200.0, -0.5, 0.05, 0.8, 0.0, 2.0, 1.0, 1.0]);
        settings[18] = 1.0;
        settings[19] = 1.5;
        settings[20] = 65536.0;
        settings[21] = 1.0;
        settings[22] = 1.0;
        settings[23] = 9.81;
        settings[24] = 1.0;
        assert_eq!(lq_settings(settings.as_ptr(), 25), LQ_OK);
        // liquid type 1: the pack's semen (density, viscosities, Cross, surface tension, colour, turbid; yield 3.9 Pa; the
        // network G 20 Pa, lambda 100 s, breaking 15 Pa, coagulation 10 s), no MPM flag ([22] 0)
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
        t[18] = 20.0;
        t[19] = 100.0;
        t[20] = 15.0;
        t[21] = 10.0;
        assert_eq!(lq_set_type(1, t.as_ptr(), 23), LQ_OK);
        // skin's wetting (the default character profile): advancing 80, receding 50 degrees
        let skin = [80.0f32, 50.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0];
        assert_eq!(lq_set_wetting(0, skin.as_ptr(), 8), LQ_OK);
        let character = [-0.25f32, 0.15, -0.2, 0.25, 0.55, 0.2];
        let top = HI[1];
        // the jet: 15 cm over the box's top, straight down
        let mut jet = [0.0f32; 16];
        jet[0] = 1.0;
        jet[1] = 1.0;
        jet[2..5].copy_from_slice(&[0.0, top + 0.15, 0.0]);
        jet[5..8].copy_from_slice(&[0.0, -1.0, 0.0]);
        jet[8] = 0.004;
        jet[9] = 1.5;
        let images = std::env::var_os("LIQUID_IMAGES").map(std::path::PathBuf::from);
        let (width, height) = if images.is_some() { (1920, 1080) } else { (512, 288) };
        let cam = Camera::new([0.0, top + 0.25, -0.30], [0.0, top, 0.0], [0.0, 1.0, 0.0], width, height);
        let fps = test_fps();
        // two seconds of frames without liquid first, at the game's pace: AMPM's worker makes its pipelines (3.7 s once in
        // the game, a cold driver cache); a jet before them is not taken
        let warm = (2.0 * fps).round() as i32;
        let pour = (0.5 * fps).round() as i32;
        let frames = warm + (3.0 * fps).round() as i32;
        let mut st = [0f32; 17];
        let mut lowest_after = f32::MAX;
        for f in 0..frames {
            frame_boxes(&mut warp, &heap, &owners, records, tlas, f, if f >= warm && f < warm + pour { &jet } else { &[] }, &character, &cam);
            assert_eq!(warp.check(&format!("ampm body frame {f}")), 0, "the debug layer reported errors in frame {f}");
            // the frames' pace (the worker runs beside them), or back to back
            std::thread::sleep(std::time::Duration::from_secs_f64(1.0 / fps));
            let got = lq_ampm_stats(st.as_mut_ptr(), st.len() as i32) == 1 && st[0] > 0.0 && st[8].is_finite();
            // the lowest particle once the jet has had time to land (the snapshot's world height)
            if got && f > warm + (1.0 * fps) as i32 {
                lowest_after = lowest_after.min(st[8]);
            }
            if f % (fps as i32 / 3).max(1) == 0 || f == frames - 1 {
                println!(
                    "{pace} frame {f}: AMPM particles {} ({:.3} mL) blocks {} substeps {} of {:.0} us, fastest {:.2} m/s, {:.3} s behind, gone {}, chunks {}, lowest {:.4} m, chunk {:.1} ms GPU, {} tiles asking for bricks, bricks taken {} times; {} of {} frames drew it, {} brick builds",
                    st[0], st[11], st[1], st[2], st[3] * 1e6, st[4], st[5], st[6], st[7], st[8], st[9], st[12], st[13], st[15], st[14], st[16]
                );
            }
        }
        // the liquid's surface of the last frame: its texels' chords times their cross-sections
        let (w, h, a, b) = read_surface(&warp);
        let (mut volume, mut covered) = (0.0f64, 0u32);
        for y in 0..h {
            for x in 0..w {
                let at = (y * w + x) as usize;
                if b[at][3] & 1 == 0 {
                    continue;
                }
                covered += 1;
                volume += f64::from(a[at][3] * 1e-3) * f64::from(cam.texel_area(x, y, a[at][2]));
            }
        }
        println!(
            "ampm body, {pace}: {:.3} mL in AMPM, lowest after landing {:.4} m (the top at {top}); the surface shows {:.3} mL in {covered} texels",
            st[11],
            lowest_after,
            volume * 1e6
        );
        // (2026-11-18: did the film's drawing at the solver's resolution wash its milkiness out?) the drawn
        // layer's thickness over its area (percentiles, area-weighted) and how milky it is: its own diffuse reflectance as the
        // composite takes it, Kubelka-Munk with the pack's semen at 550 nm (sigma_s' 1.20, sigma_a 0.00006 /mm: K = 2 sigma_a,
        // S = 3/4 sigma_s' - 1/4 sigma_a, LiquidSurface.shader), averaged over the area; and the area over 0.3 of it
        {
            let (sa, ss) = (0.00006f64, 1.20f64);
            let (kk, s) = (2.0 * sa, 0.75 * ss - 0.25 * sa);
            let aa = 1.0 + kk / s;
            let bb = (aa * aa - 1.0f64).max(0.0).sqrt();
            let km = |t: f64| {
                let x = (bb * s * t).min(30.0);
                x.sinh() / (aa * x.sinh() + bb * x.cosh())
            };
            let mut cells: Vec<(f64, f64)> = Vec::new(); // (thickness mm, area m2)
            for y in 0..h {
                for x in 0..w {
                    let at = (y * w + x) as usize;
                    if b[at][3] & 1 != 0 {
                        cells.push((f64::from(a[at][3]), f64::from(cam.texel_area(x, y, a[at][2]))));
                    }
                }
            }
            cells.sort_by(|p, q| p.0.partial_cmp(&q.0).unwrap_or(std::cmp::Ordering::Equal));
            let area: f64 = cells.iter().map(|c| c.1).sum();
            let at_share = |f: f64| {
                let mut run = 0.0;
                for c in &cells {
                    run += c.1;
                    if run >= f * area {
                        return c.0;
                    }
                }
                cells.last().map(|c| c.0).unwrap_or(0.0)
            };
            let milky: f64 = cells.iter().map(|c| km(c.0) * c.1).sum::<f64>() / area.max(1e-12);
            let white: f64 = cells.iter().filter(|c| km(c.0) > 0.3).map(|c| c.1).sum::<f64>() / area.max(1e-12);
            println!(
                "ampm body optics, {pace}: {:.1} cm2 drawn, thickness mm p10 {:.3} p50 {:.3} p90 {:.3} max {:.3}; its reflectance (KM, 550 nm) {:.3} on average, {:.1} % of the area over 0.3; mean thickness {:.3} mm",
                area * 1e4,
                at_share(0.1),
                at_share(0.5),
                at_share(0.9),
                cells.last().map(|c| c.0).unwrap_or(0.0),
                milky,
                white * 100.0,
                volume / area.max(1e-12) * 1e3
            );
        }
        if let Some(dir) = images {
            write_images(&dir, if unpaced { "ampm_body_60fps" } else { "ampm_body" }, &cam, &a, &b, &floor_behind(cam.eye), [0.3, 0.8, -0.5], &[MILK, MILK]);
        }
        let mut failed = Vec::new();
        if !(st[11] > 1.7 && st[11] < 2.3) {
            failed.push(format!("{pace}: AMPM holds {:.3} mL of 2", st[11]));
        }
        if !(lowest_after > top - 0.004) {
            failed.push(format!("{pace}: the liquid went down to {lowest_after:.4} m (the box's top at {top})"));
        }
        if covered < 50 || !(volume * 1e6 > 0.5 * f64::from(st[11])) {
            failed.push(format!("{pace}: the surface shows {:.3} mL in {covered} texels of {:.3} mL", volume * 1e6, st[11]));
        }
        assert_eq!(lq_destroy(), LQ_OK);
        warp.check("ampm body destroy");
        failed
    }
}
