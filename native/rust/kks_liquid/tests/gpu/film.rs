//! P1b on WARP with the debug layer: a film on a vertical 20 x 20 cm mesh (in the bridge's tables, its rectangle in the
//! wetness atlas, drawn into the geometry map), no particles to begin with. On a surface the liquid wets well the film runs
//! down (and its volume stays); on a skin-like surface (advancing 80, receding 50 degrees) a thin film is held by contact
//! angle hysteresis; more film than the surface can hold gathers into drops that become particles. The atlas is read back
//! the way Unity sees it (its D3D11 view).

use crate::common::*;
use crate::view::*;
use kks_liquid::abi::LqFrame;
use kks_liquid::gpu::counter;
use kks_liquid::*;
use windows::core::Interface;

const MESH: i32 = 77;

struct Measure {
    volume: f64,   // um x texels
    centroid: f64, // down the rectangle: 0 top, 1 bottom
    front: u32,    // the lowest row with film (more than 5 um), in texels from the rectangle's top
}

fn measure(warp: &Warp) -> Measure {
    let (size, texels) = read_atlas(warp);
    let (x0, y0, w, h) = rect_of(MESH, size).expect("the mesh has a rectangle");
    let (mut volume, mut moment, mut front) = (0.0f64, 0.0f64, 0u32);
    for y in y0..y0 + h {
        for x in x0..x0 + w {
            let t = texels[(y * size + x) as usize];
            let film = f64::from(t[0] + t[1]);
            volume += film;
            moment += film * (f64::from(y - y0) + 0.5) / f64::from(h);
            if film > 5.0 {
                front = front.max(y - y0);
            }
        }
    }
    Measure { volume, centroid: if volume > 0.0 { moment / volume } else { 0.0 }, front }
}

/// One run on the check's one liquid system, shared by the runs: everything cleared and the wetness atlas made anew (one
/// frame with it off: the release and the remaking checked too; `reset`: lq_reset in lq_clear's place), the wetting profile, a band of film (u 0.2 - 0.8 by
/// `band` in v); the film measured after the first frame and after the last, and the particles alive at the end.
/// LIQUID_TRACE: the film and the particles every 8th frame (LIQUID_TRACE=all: every frame)
/// LIQUID_IMAGES=<folder>: the rectangle's films at the first frame, a quarter, half way and the last (`name`_films_NNN.png),
/// and where particles are left, one more frame with the liquid surface on from 35 cm in front (`name`_preview_*.png)
#[allow(clippy::too_many_arguments)]
fn run(
    warp: &mut Warp,
    heap: &BridgeHeap,
    mesh: &Mesh,
    tlas: u64,
    name: &str,
    wetting: [f32; 4],
    film: f32,
    band: (f32, f32),
    frames: i32,
    turbid: bool,
    reset: bool,
) -> (Measure, Measure, i32, f64) {
    let images = std::env::var_os("LIQUID_IMAGES").map(std::path::PathBuf::from);
    unsafe {
        // the low tier (a 2048 atlas, 8 bits), no debug points, the films flowing
        let mut settings: [f32; 19] =
            [1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 30.0, 200.0, -50.0, 0.05, 0.8, 0.0, 2.0, 1.0, 1.0, 1.0];
        let owners = [mesh.owner(MESH, 0)];
        let identity = {
            let mut m = [0.0f32; 16];
            for i in 0..4 {
                m[i * 5] = 1.0;
            }
            m
        };
        // a fresh start: particles cleared, the atlas released (frame 0, wetness off) and made again from frame 1 (`reset`:
        // lq_reset in lq_clear's place, the same inputs)
        assert_eq!(if reset { lq_reset() } else { lq_clear() }, LQ_OK);
        settings[16] = 0.0;
        assert_eq!(lq_settings(settings.as_ptr(), 19), LQ_OK);
        let mut first = None;
        for f in 0..=frames {
            if f == 1 {
                settings[16] = 1.0;
                assert_eq!(lq_settings(settings.as_ptr(), 19), LQ_OK);
                assert_eq!(lq_set_wetting(0, wetting.as_ptr(), 4), LQ_OK);
                let (clear, cloudy) = if turbid { (0.0, film) } else { (film, 0.0) };
                assert_eq!(lq_deposit_surface(MESH, 0.2, band.0, 0.8, band.1, clear, cloudy), LQ_OK);
            }
            assert_eq!(lq_commit(f, f64::from(f) / 60.0, 0, std::ptr::null(), 0, std::ptr::null()), LQ_OK);
            let frame = LqFrame {
                list: warp.list.as_raw(),
                heap: heap.heap.as_raw(),
                owners: owners.as_ptr(),
                tlas,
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
                camera_pos: [0.0, 0.1, 1.0],
                view_proj: identity,
                inv_gpu_view_proj: identity,
            };
            assert_eq!(lq_record(&frame), LQ_OK);
            assert_eq!(lq_end_frame(warp.list.as_raw()), LQ_OK);
            warp.run();
            assert_eq!(warp.check(&format!("frame {f}")), 0, "the debug layer reported errors in frame {f}");
            assert_eq!(warp.dev.GetDeviceRemovedReason(), Ok(()), "the device was removed in frame {f}");
            if f == 1 {
                first = Some(measure(warp));
            }
            if let Some(dir) = images.as_ref().filter(|_| [1, frames / 4, frames / 2, frames].contains(&f)) {
                std::fs::create_dir_all(dir).unwrap();
                let (size, texels) = read_atlas(warp);
                let rect = rect_of(MESH, size).expect("the mesh has a rectangle");
                write_films(&dir.join(format!("{name}_films_{f:03}.png")), &texels, size, rect, 6);
            }
            // LIQUID_TRACE: every 8th frame; LIQUID_TRACE=all: every frame, with the frame's work and times
            let trace = std::env::var("LIQUID_TRACE").ok();
            if f >= 1 && (trace.as_deref() == Some("all") || (trace.is_some() && f % 8 == 7)) {
                let m = measure(warp);
                let mut stats = [0i32; kks_liquid::state::STAT_COUNT];
                let mut ms = [0f32; 8];
                lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), 8);
                println!(
                    "frame {f}: film {:.0} um texels, centroid {:.3}, front row {}, particles {} (attached {}, emitted {}, dropped {}); work {} steps {} {}, atlas {:.3} ms",
                    m.volume,
                    m.centroid,
                    m.front,
                    stats[counter::ALIVE],
                    stats[counter::ATTACHED],
                    stats[counter::EMITTED],
                    stats[counter::DROPPED],
                    stats[counter::COUNT + 2],
                    stats[counter::COUNT],
                    stats[counter::COUNT + 1],
                    ms[7]
                );
            }
        }
        let last = measure(warp);
        if let Some(report) = warp.removed() {
            panic!("after reading the atlas back: {report}");
        }
        let mut stats = [0i32; kks_liquid::state::STAT_COUNT];
        assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, std::ptr::null_mut(), 0), 1);
        let log = LOG.lock().unwrap().clone();
        assert!(log.iter().all(|l| !l.contains("failed") && !l.contains("internal error")), "{log:?}");
        if let Some(dir) = images.as_ref().filter(|_| stats[counter::ALIVE] > 0) {
            // the liquid surface from 35 cm in front of the mesh, lit from above and in front
            let mut on = [0.0f32; 23];
            on[..19].copy_from_slice(&settings);
            on[19] = 1.5;
            on[20] = 8192.0;
            on[21] = 1.0;
            on[22] = 1.0;
            assert_eq!(lq_settings(on.as_ptr(), 23), LQ_OK);
            let light = [0.3f32, 1.0, 0.5];
            let l = normalized(light);
            let lights = [l[0], l[1], l[2], 1.0, 1.0, 1.0, 1.0, 0.0, 0.0, 0.0, 0.0, 0.0];
            assert_eq!(lq_set_lights(lights.as_ptr(), 12), LQ_OK);
            let cam = Camera::new([0.0, 0.1, 0.35], [0.0, 0.07, 0.0], [0.0, 1.0, 0.0], 1920, 1080);
            frame(warp, heap, &owners, mesh.record.GetGPUVirtualAddress(), tlas, frames + 1, &[], &cam);
            let (_, _, a, b) = read_surface(warp);
            // behind: the mesh (a light grey wall at z = 0, x -0.1 .. 0.1, y 0 .. 0.2), a dark room round it
            let eye = cam.eye;
            let wall = move |d: [f32; 3]| -> f32 {
                if d[2] >= -1e-4 {
                    return 0.15;
                }
                let s = -eye[2] / d[2];
                let (x, y) = (eye[0] + d[0] * s, eye[1] + d[1] * s);
                if x.abs() <= 0.1 && (0.0..=0.2).contains(&y) {
                    0.6
                } else {
                    0.15
                }
            };
            write_images(dir, name, &cam, &a, &b, &wall, light, &[WATER, MILK]);
        }
        // the particles' liquid (m3; LIQUID_DUMP, set by the check): what drops took up from the film is theirs now, so a
        // particle may hold more than its first volume
        let liquid: f64 = [0, 1].iter().flat_map(|&l| dump(l)).filter(|q| q[3] == 1.0 || q[3] == 2.0).map(|q| f64::from(q[4]) / 1000.0).sum();
        (first.unwrap(), last, stats[counter::ALIVE], liquid)
    }
}

/// (2026-11-18, lq_reset) `n` frames with nothing put on the mesh (the atlas on): what is left - texels not dry, rectangles,
/// particles alive, the ledger's volumes (uL: emitted, particles, film, soaked, residue, evaporated, lost)
fn idle(warp: &mut Warp, heap: &BridgeHeap, mesh: &Mesh, tlas: u64, n: i32) -> (usize, i32, i32, Vec<i32>) {
    unsafe {
        let owners = [mesh.owner(MESH, 0)];
        let identity = {
            let mut m = [0.0f32; 16];
            for i in 0..4 {
                m[i * 5] = 1.0;
            }
            m
        };
        for f in 0..n {
            assert_eq!(lq_commit(f, f64::from(f) / 60.0, 0, std::ptr::null(), 0, std::ptr::null()), LQ_OK);
            let frame = LqFrame {
                list: warp.list.as_raw(),
                heap: heap.heap.as_raw(),
                owners: owners.as_ptr(),
                tlas,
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
                camera_pos: [0.0, 0.1, 1.0],
                view_proj: identity,
                inv_gpu_view_proj: identity,
            };
            assert_eq!(lq_record(&frame), LQ_OK);
            assert_eq!(lq_end_frame(warp.list.as_raw()), LQ_OK);
            warp.run();
            assert_eq!(warp.check(&format!("idle frame {f}")), 0, "the debug layer reported errors in idle frame {f}");
        }
        let wet = read_atlas_all(warp).1.iter().filter(|t| t.iter().any(|&v| v != 0.0)).count();
        let (mut ids, mut st, mut sets) = ([0i32; 64], [0f32; 256], [0i32; 64]);
        let rects = lq_get_rects(ids.as_mut_ptr(), st.as_mut_ptr(), sets.as_mut_ptr(), 64).max(0);
        let mut stats = [0i32; kks_liquid::state::STAT_COUNT];
        assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, std::ptr::null_mut(), 0), 1);
        let volumes = (kks_liquid::state::STAT_VOL_EMITTED..=kks_liquid::state::STAT_VOL_LOST).map(|k| stats[k]).collect();
        (wet, rects, stats[counter::ALIVE], volumes)
    }
}

pub fn films_run_down_and_hang() {
    unsafe {
        let mut warp = Warp::new();
        let heap = BridgeHeap::new(&warp.dev);
        // 20 x 20 cm, vertical (the x-y plane), v down the surface: uv (0, 0) at the top left
        let positions = vec![-0.1, 0.2, 0.0, 0.1, 0.2, 0.0, 0.1, 0.0, 0.0, -0.1, 0.0, 0.0];
        let uvs = vec![0.0, 0.0, 1.0, 0.0, 1.0, 1.0, 0.0, 1.0];
        let indices = vec![0, 1, 2, 0, 2, 3];
        let mesh = Mesh::new(&warp, &heap, 0, positions, [0.0, 0.0, 1.0], indices, uvs);
        let (blas, _blas_scratch) = warp.blas(mesh.gpu_positions.GetGPUVirtualAddress(), 4, 12, Some((mesh.gpu_indices.GetGPUVirtualAddress(), 6)));
        let (tlas, _tlas_scratch, _instances) = warp.tlas(&blas, 0, 0x01);
        warp.run();
        let tlas = tlas.GetGPUVirtualAddress();
        // the particles read back (their liquid: run()); as it was afterwards
        let dump_was = std::env::var_os("LIQUID_DUMP");
        std::env::set_var("LIQUID_DUMP", "1");
        assert_eq!(lq_create(&heap.create_info(&warp)), LQ_OK);
        // a drop from a film: a particle's volume (5 mm spacing: 125 uL), in um x texels at this rectangle's 535 texels a
        // metre (about 36000)
        let texel = 1.0 / (128.0 * (0.7f64 / 0.04).sqrt());
        let drop = 0.005f64.powi(3) / (texel * texel * 1e-6);

        // a surface the liquid wets well (advancing 20, receding 10 degrees): 400 um runs down; at the bottom edge it may
        // gather into the first drops
        let (before, after, particles, _) = run(&mut warp, &heap, &mesh, tlas, "wetting", [20.0, 10.0, 0.0, 0.0], 400.0, (0.15, 0.35), 120, false, false);
        println!(
            "wetting: film {:.0} -> {:.0} um texels, {particles} particles, centroid {:.3} -> {:.3}",
            before.volume, after.volume, before.centroid, after.centroid
        );
        assert!(before.volume > 0.0 && (before.centroid - 0.25).abs() < 0.05, "the band where it was put");
        assert!(after.centroid > before.centroid + 0.3, "the film did not run down: {:.3} -> {:.3}", before.centroid, after.centroid);
        let kept = (after.volume + f64::from(particles) * drop) / before.volume;
        assert!((0.85..1.15).contains(&kept), "film + particles {kept:.3} of the film there was (8-bit atlas)");

        // (2026-11-18) lq_reset: the same run once more after it is this first run - a fresh process's, nothing before it -
        // with the same inputs; after lq_clear (the atlas released too) for the difference: its clocks, the frames before
        // and the rest stay
        let line = |m: &(Measure, Measure, i32, f64)| {
            format!(
                "film {:.1} -> {:.1} um texels, centroid {:.4} -> {:.4}, front {} -> {}, {} particles",
                m.0.volume, m.1.volume, m.0.centroid, m.1.centroid, m.0.front, m.1.front, m.2
            )
        };
        let fresh = (before, after, particles, 0.0);
        let cleared = run(&mut warp, &heap, &mesh, tlas, "wetting", [20.0, 10.0, 0.0, 0.0], 400.0, (0.15, 0.35), 120, false, false);
        let reset = run(&mut warp, &heap, &mesh, tlas, "wetting", [20.0, 10.0, 0.0, 0.0], 400.0, (0.15, 0.35), 120, false, true);
        println!("reset: the wetting run in a fresh process: {}", line(&fresh));
        println!("reset: the same after lq_clear:           {}", line(&cleared));
        println!("reset: the same after lq_reset:           {}", line(&reset));
        let near = |a: f64, b: f64| (a - b).abs() <= 1e-4 * a.abs().max(b.abs()).max(1.0);
        assert!(
            near(fresh.0.volume, reset.0.volume) && near(fresh.1.volume, reset.1.volume) && near(fresh.1.centroid, reset.1.centroid) && fresh.1.front == reset.1.front && fresh.2 == reset.2,
            "the run after lq_reset is not the fresh process' run: {} / {}",
            line(&fresh),
            line(&reset)
        );

        // skin-like (advancing 80, receding 50 degrees): 60 um is held (its front does not move)
        let (before, after, _, _) = run(&mut warp, &heap, &mesh, tlas, "skin", [80.0, 50.0, 0.0, 0.0], 60.0, (0.15, 0.35), 60, false, false);
        println!(
            "skin: film {:.0} -> {:.0} um texels, centroid {:.3} -> {:.3}, front row {} -> {}",
            before.volume, after.volume, before.centroid, after.centroid, before.front, after.front
        );
        // inside the film it drains down to its front; the front (a contact line on skin) is held
        assert!(after.front <= before.front + 2, "a thin film on skin ran: its front row {} -> {}", before.front, after.front);
        let kept = after.volume / before.volume;
        assert!((0.85..1.15).contains(&kept), "volume {kept:.3} of what it was");

        // more than the surface holds (500 um over 0.1 - 0.5 of it) runs down and gathers at the bottom edge, where it is as
        // thick as a film gets (a puddle's height, about 0.7 mm here; 8 bits hold 0.8): drops of a particle's volume become
        // attached particles
        let (before, after, particles, liquid) = run(&mut warp, &heap, &mesh, tlas, "drops", [20.0, 10.0, 0.0, 0.0], 500.0, (0.1, 0.5), 180, false, false);
        println!(
            "drops: film {:.0} -> {:.0} um texels, {particles} particles ({:.0} um texels each), centroid {:.3} -> {:.3}",
            before.volume, after.volume, drop, before.centroid, after.centroid
        );
        assert!(particles > 0, "no drops became particles");
        assert!(after.volume < before.volume - 0.5 * drop, "the film did not lose the drops' volume");
        let total = after.volume + liquid / (texel * texel * 1e-6);
        // the particles leave a film where they slide (P1), so the film may hold some of their volume again
        assert!((0.85..1.15).contains(&(total / before.volume)), "film + particles {:.3} of the film there was", total / before.volume);

        // the same of a turbid liquid that asks for 1.5 mm (a lotion as runny as water here, so that it gathers as fast): its
        // drops go to the fine layer at the fine layer's volume, none to the coarse one
        let turbid: [f32; 16] = [1000.0, 0.001, 0.001, 0.0, 1.0, 0.0728, 0.01, 0.0, 50.0, 0.1, 0.9, 0.9, 0.85, 1.0, 0.0, 1.5];
        assert_eq!(lq_set_type(1, turbid.as_ptr(), 16), LQ_OK);
        let (before, after, particles, liquid) = run(&mut warp, &heap, &mesh, tlas, "fine drops", [20.0, 10.0, 0.0, 0.0], 500.0, (0.1, 0.5), 180, true, false);
        let mut stats = [0i32; kks_liquid::state::STAT_COUNT];
        assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, std::ptr::null_mut(), 0), 1);
        let fine = stats[kks_liquid::state::STAT_FINE_ALIVE];
        let fine_drop = drop * (0.0015f64 / 0.005).powi(3);
        println!(
            "fine drops: film {:.0} -> {:.0} um texels, {particles} particles, {fine} of them fine ({fine_drop:.0} um texels each)",
            before.volume, after.volume
        );
        assert!(fine > 0 && fine == particles, "a fine liquid's drops: {fine} fine of {particles}");
        let total = after.volume + liquid / (texel * texel * 1e-6);
        assert!((0.85..1.15).contains(&(total / before.volume)), "film + particles {:.3} of the film there was", total / before.volume);

        // a gel (design section 17): a yield stress of 10 Pa holds a film up to tau_y / (rho g) = 1 mm on the wall; 400 um of
        // it stays where water's ran down (the first run)
        let mut gel = turbid;
        gel[1] = 30.0;
        gel[2] = 30.0;
        let mut values = gel.to_vec();
        values.push(10.0);
        assert_eq!(lq_set_type(1, values.as_ptr(), 17), LQ_OK);
        let (before, after, _, _) = run(&mut warp, &heap, &mesh, tlas, "gel", [20.0, 10.0, 0.0, 0.0], 400.0, (0.15, 0.35), 120, true, false);
        println!("gel: film {:.0} -> {:.0} um texels, centroid {:.3} -> {:.3}", before.volume, after.volume, before.centroid, after.centroid);
        assert!((after.centroid - before.centroid).abs() < 0.02, "a 10 Pa gel film ran: {:.3} -> {:.3}", before.centroid, after.centroid);

        // drying (design section 30): the same gel evaporating at 2 um/s, a tenth of it solids: what dries leaves a tenth of
        // itself as residue (the atlas' fourth channel, micrometres of dry matter)
        let mut drying = gel.to_vec();
        drying[14] = 2.0;
        drying.push(10.0);
        drying.push(0.1);
        assert_eq!(lq_set_type(1, drying.as_ptr(), 18), LQ_OK);
        let (before, after, _, _) = run(&mut warp, &heap, &mesh, tlas, "drying", [20.0, 10.0, 0.0, 0.0], 400.0, (0.15, 0.35), 120, true, false);
        let (_, all) = read_atlas_all(&warp);
        let residue: f64 = all.iter().map(|t| f64::from(t[3])).sum();
        let dried = before.volume - after.volume;
        println!("drying: film {:.0} -> {:.0} um texels, residue {residue:.0} um texels ({:.3} of what dried)", before.volume, after.volume, residue / dried.max(1.0));
        assert!(dried > 0.0 && (0.07..0.13).contains(&(residue / dried)), "residue {residue:.0} of {dried:.0} dried");
        // film + residue lose what evaporated: 2 um/s over the 119 frames (the film thins at 2 / (1 - 0.1) um/s)
        let texels = all.iter().filter(|t| t[1] > 1.0).count() as f64;
        let lost = (dried - residue) / (texels.max(1.0) * 2.0 * 119.0 / 60.0);
        println!("drying: {texels} wet texels lost {lost:.3} of 2 um/s");
        assert!((0.85..1.1).contains(&lost), "film + residue lost {lost:.3} of the evaporation");

        // (2026-11-18) lq_reset after the drying: its films, residue and drops gone - the atlas dry, no particle, the ledger
        // at nought, the mesh's rectangle alone (a character's mesh has one from the atlas' first frame: a scene just
        // entered). lq_clear before it, for the difference: its particles go, the atlas stays (the films as let out)
        let wet_before = read_atlas_all(&warp).1.iter().filter(|t| t.iter().any(|&v| v != 0.0)).count();
        assert_eq!(lq_clear(), LQ_OK);
        let cleared = idle(&mut warp, &heap, &mesh, tlas, 3);
        assert_eq!(lq_reset(), LQ_OK);
        let reset = idle(&mut warp, &heap, &mesh, tlas, 3);
        println!("reset: {wet_before} texels not dry after the drying; after lq_clear {cleared:?}; after lq_reset {reset:?} (texels not dry, rectangles, particles, the ledger in uL)");
        assert!(reset.0 == 0 && reset.1 == 1 && reset.2 == 0 && reset.3.iter().all(|&v| v == 0), "left after lq_reset: {reset:?}");

        assert_eq!(lq_destroy(), LQ_OK);
        match dump_was {
            Some(v) => std::env::set_var("LIQUID_DUMP", v),
            None => std::env::remove_var("LIQUID_DUMP"),
        }
        if let Some(report) = warp.removed() {
            panic!("after destroying the liquid: {report}");
        }
        assert_eq!(ledger(0), 0, "video memory left in the ledger");
        assert_eq!(ledger(1), 0, "system memory left in the ledger");
    }
}
