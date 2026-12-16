//! (design section 85) AMPM off a body onto the room's floor, as the game's semen test of 2026-11-13 15:31 drove it: the
//! 12 mL on her breast ran down her side to the floor beside her and went through it (the lowest particle 0.04 m, then the
//! AMPM box's bottom at -0.2 m within a second); with her body in motion the same during the pour. A closed body (a
//! character's mesh, a box 24 x 16 x 20 cm, its bottom 1 cm under the floor as a back lying on it is) on a room's floor (an
//! open sheet, instance mask 0x04, as the game's tatami); the bot's test jet (semen, 4 mL/s at 1.5 m/s straight down from
//! 15 cm) 3 cm in from the body's edge for 3 s: most of it runs off that edge onto the floor beside the body. Checks after
//! it settles: nothing under the floor (the lowest particle no lower than 5 mm under it), the volume there. LIQUID_FPS=21:
//! the game's frame rate in that run (the frames' pace too). LIQUID_IMAGES=<folder>: the last frame's surface as PNGs.
//! Variants (diagnostics): LIQUID_LEDGE_BOTTOM=<m> the body's bottom (-0.01: pressed 1 cm into the floor), LIQUID_LEDGE_NOBOX=1
//! the floor alone (the same jet, 30 cm over it), LIQUID_LEDGE_SECONDS=<s> how long after the jet starts (8).
//! LIQUID_LEDGE_ROUNDS=<n> / LIQUID_LEDGE_BETWEEN=reset|clear (2026-11-18): the run n times, lq_reset (or lq_clear) between.

use crate::common::*;
use crate::edge::slab;
use crate::view::*;
use kks_liquid::*;

const FLOOR: i32 = 92;
const BODY: i32 = 93;

pub fn ampm_ledge() {
    unsafe {
        let mut warp = Warp::new();
        let heap = BridgeHeap::new(&warp.dev);
        let f = 2.0f32;
        let floor = Mesh::new(&warp, &heap, 0, vec![-f, 0.0, -f, f, 0.0, -f, f, 0.0, f, -f, 0.0, f], [0.0, 1.0, 0.0], vec![0, 2, 1, 0, 3, 2], vec![0.0, 0.0, 1.0, 0.0, 1.0, 1.0, 0.0, 1.0]);
        // the body: x within 12 cm of 0, z within 10 cm, y -0.01 .. 0.15
        let env = |k: &str| std::env::var(k).ok().and_then(|v| v.parse::<f32>().ok());
        let bottom = env("LIQUID_LEDGE_BOTTOM").unwrap_or(-0.01);
        let nobox = std::env::var("LIQUID_LEDGE_NOBOX").is_ok_and(|v| v == "1");
        let seconds = f64::from(env("LIQUID_LEDGE_SECONDS").unwrap_or(8.0));
        // LIQUID_LEDGE_THRUST=1 (2026-11-14, the game's own finish with the thrusting loop held: the liquid round her hips on
        // the floor went through it, no request over the room): two seconds after the pour the body moves up and down, 2 Hz,
        // 3 cm, its bottom from 4 cm into the floor to 2 cm over it - the hips pressing on the liquid on the floor
        let thrust = std::env::var("LIQUID_LEDGE_THRUST").is_ok_and(|v| v == "1");
        let top = 0.15f32;
        let half = [0.12f32, 0.5 * (top - bottom), 0.10];
        let (p, ix, uv) = slab([0.0, 0.5 * (top + bottom), 0.0], half);
        let body = Mesh::new(&warp, &heap, 1, p, [1.0, 0.0, 0.0], ix, uv);
        println!("ledge: the body's bottom at {bottom} m{}, {seconds} s", if nobox { " (left out: the floor alone)" } else { "" });
        let (floor_blas, _s0) = warp.blas(floor.gpu_positions.GetGPUVirtualAddress(), 4, 12, Some((floor.gpu_indices.GetGPUVirtualAddress(), 6)));
        let (body_blas, _s1) =
            warp.blas(body.gpu_positions.GetGPUVirtualAddress(), (body.positions.len() / 3) as u32, 12, Some((body.gpu_indices.GetGPUVirtualAddress(), body.indices.len() as u32)));
        let identity = [1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0];
        let (tlas, _scratch, _instances) = if nobox {
            warp.tlas_many(&[(&floor_blas, 0, 0x04, identity)])
        } else {
            warp.tlas_many(&[(&floor_blas, 0, 0x04, identity), (&body_blas, 1, 0x01, identity)])
        };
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
        let all_owners = [floor.owner(FLOOR, 0), body.owner(BODY, 1)];
        let owners = if nobox { &all_owners[..1] } else { &all_owners[..] };
        // LIQUID_LEDGE_RESTARTS=<n> (2026-11-18: ~330 MB of the card's memory kept per scene load with the liquid
        // on): the liquid made, run and destroyed n times on the one device (the bridge keeps its device across scenes), this
        // process's use of the card's memory after each destroy
        let restarts = std::env::var("LIQUID_LEDGE_RESTARTS").ok().and_then(|v| v.parse::<u32>().ok()).unwrap_or(1).max(1);
        let vram = |w: &Warp| -> f64 {
            let mut info = windows::Win32::Graphics::Dxgi::DXGI_QUERY_VIDEO_MEMORY_INFO::default();
            match &w.adapter3 {
                Some(a) if a.QueryVideoMemoryInfo(0, windows::Win32::Graphics::Dxgi::DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &mut info).is_ok() => info.CurrentUsage as f64 / 1048576.0,
                _ => -1.0,
            }
        };
        println!("ledge restarts: before the first {:.0} MB", vram(&warp));
        let mut failed = Vec::new();
        for restart in 0..restarts {
            assert_eq!(lq_create(&heap.create_info(&warp)), LQ_OK);
            assert_eq!(lq_set_mesh(BODY, 1, -1), LQ_OK); // closed
            // as ampm_body: the low tier, kill height 0.5 m under the floor, the liquid's surface on; [24] AMPM on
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
            // the pack's semen as in ampm_body (its network makes AMPM take it)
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
            let skin = [80.0f32, 50.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0];
            assert_eq!(lq_set_wetting(0, skin.as_ptr(), 8), LQ_OK);
            let character = [-half[0] - 0.01, bottom - 0.01, -half[2] - 0.01, half[0] + 0.01, top + 0.01, half[2] + 0.01];
            let characters: &[f32] = if nobox { &[] } else { &character };
            // the jet: 15 cm over the top, 3 cm in from the +x edge, straight down
            let mut jet = [0.0f32; 16];
            jet[0] = 1.0;
            jet[1] = 1.0;
            jet[2..5].copy_from_slice(&[half[0] - 0.03, top + 0.15, 0.0]);
            jet[5..8].copy_from_slice(&[0.0, -1.0, 0.0]);
            jet[8] = 0.004;
            jet[9] = 1.5;
            // LIQUID_LEDGE_FINISH=1 (2026-11-17, the start-of-job blow-up): the game's finish instead - four jets from one nozzle
            // 6 cm over the body's top near its +x edge, (0, -0.2, 0.98) nearly level, 3.4 / 9.2 / 12.6 / 12.6 mL/s at 0.42 /
            // 1.15 / 1.58 / 1.58 m/s (the 657283e / 0a27e26 logs' emitters)
            let finish = std::env::var("LIQUID_LEDGE_FINISH").is_ok_and(|v| v == "1");
            let lockstep = std::env::var("LIQUID_LEDGE_LOCKSTEP").is_ok_and(|v| v == "1");
            let mut jets: Vec<f32> = jet.to_vec();
            if finish {
                jets.clear();
                let dl = (0.04f32 + 0.98 * 0.98).sqrt();
                // (2026-11-18, the fps 25 / 30 residue) LIQUID_LEDGE_FINISH_JETS: spread (the default, the start-of-job blow-up's
                // regression) the four 10 mm apart across; one: the strongest jet alone (the game's finish is one emitter's spurt
                // train, not four at once); overlap: the four 2 mm apart vertically as first written - discs of ~1.5 mm radius on
                // the same 1 mm lattice laid particles on each other, which blew up every run at fps 25 / 30: the emitters' known
                // weak point (they do not look whether liquid is where they lay it), tested on its own, not the regression's
                let mode = std::env::var("LIQUID_LEDGE_FINISH_JETS").unwrap_or_else(|_| "spread".into());
                let all = [(0.0034f32, 0.42f32), (0.0092, 1.15), (0.0126, 1.58), (0.0126, 1.58)];
                let chosen: Vec<(f32, f32)> = if mode == "one" { vec![all[2]] } else { all.to_vec() };
                for (k, (rate, speed)) in chosen.into_iter().enumerate() {
                    let mut e = [0.0f32; 16];
                    e[0] = 1.0 + k as f32;
                    e[1] = 1.0;
                    let (dx, dy) = if mode == "overlap" { (0.0, 0.002 * k as f32) } else { (0.010 * k as f32, 0.0) };
                    e[2..5].copy_from_slice(&[half[0] - 0.03 - dx, top + 0.06 + dy, -half[2] + 0.03]);
                    e[5..8].copy_from_slice(&[0.0, -0.2 / dl, 0.98 / dl]);
                    e[8] = rate;
                    e[9] = speed;
                    jets.extend_from_slice(&e);
                }
                println!("ledge: the game's finish ({mode})");
            }
            let images = std::env::var_os("LIQUID_IMAGES").map(std::path::PathBuf::from);
            let (width, height) = if images.is_some() { (1920, 1080) } else { (512, 288) };
            let cam = Camera::new([0.45, 0.30, -0.35], [0.12, 0.03, 0.0], [0.0, 1.0, 0.0], width, height);
            let fps = test_fps();
            // LIQUID_LEDGE_WARM=<s> (2026-11-18, the ledger): the jet's start (2 s); 0 - from the first frame, while a new process'
            // AMPM worker still builds its pipelines: the engine comes late and owes the jet that time
            let warm = (f64::from(env("LIQUID_LEDGE_WARM").unwrap_or(2.0)) * fps).round() as i32;
            let pour = (3.0 * fps).round() as i32;
            let frames = warm + (seconds * fps).round() as i32;
            // (2026-11-18, lq_reset) LIQUID_LEDGE_ROUNDS=<n>: the run n times in the one liquid system, each after the one before
            // with LIQUID_LEDGE_BETWEEN=reset (lq_reset, the default) or clear (lq_clear) and a second with nothing poured. After a
            // reset nothing may be left (no AMPM particle, the ledger at nought, the atlas dry, the rectangles the first round had
            // before its jet: the body's, a character mesh's, not the floor's), and a round's course is the first's (a scene just
            // entered): the rounds' summaries and blow-ups compared over runs
            let rounds = std::env::var("LIQUID_LEDGE_ROUNDS").ok().and_then(|v| v.parse::<i32>().ok()).unwrap_or(1).max(1);
            let between = std::env::var("LIQUID_LEDGE_BETWEEN").unwrap_or_else(|_| "reset".into());
            let gap = fps.round() as i32;
            let mut st = [0f32; 23];
            let mut base = 0i32;
            let rect_count = || {
                let (mut ids, mut st4, mut sets) = ([0i32; 64], [0f32; 256], [0i32; 64]);
                lq_get_rects(ids.as_mut_ptr(), st4.as_mut_ptr(), sets.as_mut_ptr(), 64).max(0)
            };
            let mut fresh_rects = -1;
            for round in 0..rounds {
                if rounds > 1 {
                    println!("---- ledge round {round}");
                }
                let mut lowest_after = f32::MAX;
                let mut first_under = -1i32;
                let mut most_requests = 0f32;
                for i in 0..frames {
                    let f = base + i;
                    let start = warm + pour + (2.0 * fps).round() as i32;
                    let lift = |g: i32| if thrust && g >= start { 0.03 * (2.0 * std::f32::consts::PI * 2.0 * (g - start) as f32 / fps as f32).sin() } else { 0.0 };
                    let (dy, dy_prev) = (lift(i), lift(i - 1));
                    let moving = thrust && !nobox && i >= start;
                    let mut moved = None;
                    if moving {
                        let at = |d: f32| [1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, d, 0.0, 0.0, 1.0, 0.0];
                        let (t2, s2, i2) = warp.tlas_many(&[(&floor_blas, 0, 0x04, identity), (&body_blas, 1, 0x01, at(dy))]);
                        warp.run();
                        let table2 = upload(&warp.dev, as_bytes(&crate::edge::records(at(dy), at(dy_prev))));
                        moved = Some((t2, s2, i2, table2));
                    }
                    let boxed: Vec<f32> = if characters.is_empty() { Vec::new() } else { vec![characters[0], characters[1] + dy, characters[2], characters[3], characters[4] + dy, characters[5]] };
                    let (tl, tb) = match moved.as_ref() {
                        Some((t2, _, _, table2)) => (t2.GetGPUVirtualAddress(), table2.GetGPUVirtualAddress()),
                        None => (tlas.GetGPUVirtualAddress(), table.GetGPUVirtualAddress()),
                    };
                    let chunks_before = if lq_ampm_stats(st.as_mut_ptr(), st.len() as i32) == 1 { st[7] } else { 0.0 };
                    frame_boxes(&mut warp, &heap, owners, tb, tl, f, if i >= warm && i < warm + pour { &jets } else { &[] }, &boxed, &cam);
                    std::thread::sleep(std::time::Duration::from_secs_f64(1.0 / fps));
                    // (2026-11-18, the start-of-job blow-up's repro) LIQUID_LEDGE_LOCKSTEP=1: the next frame only once the worker
                    // has run this one (a chunk more, nothing behind; at most 5 s) - paced by the wall clock alone, a loaded card
                    // had the worker take two frames in one chunk, and the run's course (and whether it blew up) followed the
                    // machine's load
                    if lockstep && i >= warm {
                        let t0 = std::time::Instant::now();
                        while t0.elapsed().as_secs_f64() < 5.0 {
                            if lq_ampm_stats(st.as_mut_ptr(), st.len() as i32) == 1 && st[7] > chunks_before && st[5] < 1e-6 {
                                break;
                            }
                            std::thread::sleep(std::time::Duration::from_millis(1));
                        }
                    }
                    if round == 0 && i == warm - 1 {
                        fresh_rects = rect_count();
                    }
                    let got = lq_ampm_stats(st.as_mut_ptr(), st.len() as i32) == 1 && st[0] > 0.0 && st[8].is_finite();
                    if got && i > warm {
                        lowest_after = lowest_after.min(st[8]);
                        most_requests = most_requests.max(st[12]);
                        if first_under < 0 && st[8] < -0.005 {
                            first_under = i;
                        }
                    }
                    if i % (fps as i32 / 3).max(1) == 0 || i == frames - 1 || (first_under == i) {
                        println!(
                            "ledge frame {i}: AMPM particles {} ({:.3} mL) blocks {} substeps {} of {:.0} us, fastest {:.2} m/s, {:.3} s behind, gone {}, chunks {}, lowest {:.4} m, chunk {:.1} ms GPU, {} tiles asking for bricks, bricks taken {} times; {} of {} frames drew it, {} brick builds",
                            st[0], st[11], st[1], st[2], st[3] * 1e6, st[4], st[5], st[6], st[7], st[8], st[9], st[12], st[13], st[15], st[14], st[16]
                        );
                    }
                }
                println!(
                    "ampm ledge: {:.3} mL in AMPM, lowest after the jet started {:.4} m (the floor at 0; first under it at frame {first_under}), at most {most_requests} tiles asking for bricks",
                    st[11], lowest_after
                );
                let which = if rounds > 1 { format!("round {round}: ") } else { String::new() };
                // (2026-11-18) the ledger: what the jets poured by the game's clock is in AMPM, gone past its faces, handed on as
                // film, owed or laid outside the box - nothing unaccounted (a stream's remainder under a disc aside: 2 % and 0.05 mL)
                let (poured, inside, owed, outside, gone, film, full) = (st[17], st[11], st[18], st[19], st[20], st[21], st[22]);
                let unaccounted = poured - inside - owed - outside - gone - film - full;
                println!(
                    "ampm ledge ledger: poured {poured:.3} mL = in AMPM {inside:.3} + owed {owed:.3} + outside the box {outside:.3} + gone {gone:.3} + film {film:.3} + the store full {full:.3} + unaccounted {unaccounted:.3}"
                );
                if !(unaccounted.abs() <= 0.02 * poured + 0.05) {
                    failed.push(format!("{which}{unaccounted:.3} mL of the {poured:.3} poured unaccounted"));
                }
                // the 12 mL of the bot's test jet (the finish's jets run on past the box: what it holds is printed, not checked)
                if !finish && !(st[11] > 10.5 && st[11] < 13.5) {
                    failed.push(format!("{which}AMPM holds {:.3} mL of 12", st[11]));
                }
                if !(lowest_after > -0.005) {
                    failed.push(format!("{which}the liquid went through the floor: down to {lowest_after:.4} m (first at frame {first_under})"));
                }
                base += frames;
                if round + 1 < rounds {
                    assert_eq!(if between == "clear" { lq_clear() } else { lq_reset() }, LQ_OK);
                    for g in 0..gap {
                        frame_boxes(&mut warp, &heap, owners, table.GetGPUVirtualAddress(), tlas.GetGPUVirtualAddress(), base + g, &[], characters, &cam);
                        std::thread::sleep(std::time::Duration::from_secs_f64(1.0 / fps));
                    }
                    base += gap;
                    let ampm = lq_ampm_stats(st.as_mut_ptr(), st.len() as i32) == 1;
                    let (particles, ml) = if ampm { (st[0], st[11]) } else { (0.0, 0.0) };
                    let mut stats = [0i32; kks_liquid::state::STAT_COUNT];
                    lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, std::ptr::null_mut(), 0);
                    let volumes: Vec<i32> = (kks_liquid::state::STAT_VOL_EMITTED..=kks_liquid::state::STAT_VOL_LOST).map(|k| stats[k]).collect();
                    let (size, texels) = read_atlas_all(&warp);
                    let wet = texels.iter().filter(|t| t.iter().any(|&v| v != 0.0)).count();
                    let rects = rect_count();
                    println!(
                        "ledge after round {round} ({between}, {gap} frames): AMPM particles {particles} ({ml:.3} mL); the ledger (uL: emitted, particles, film, soaked, residue, evaporated, lost) {volumes:?}; the atlas ({size}): {wet} texels not dry, {rects} rectangles ({fresh_rects} before the first jet)"
                    );
                    if between != "clear" && (particles > 0.0 || volumes.iter().any(|&v| v != 0) || wet > 0 || rects != fresh_rects) {
                        failed.push(format!("round {round}: left after the reset: {particles} AMPM particles, the ledger {volumes:?}, {wet} texels not dry, {rects} rectangles"));
                    }
                }
            }
            if let Some(dir) = images {
                let (w, h, a, b) = read_surface(&warp);
                let _ = (w, h);
                write_images(&dir, "ampm_ledge", &cam, &a, &b, &floor_behind(cam.eye), [0.3, 0.8, -0.5], &[MILK, MILK]);
                // the settled liquid from above and edge-on along the floor too (2026-11-13, a live test: turning the
                // camera changed the rendering completely - a sparse sheet read as dots from above, a band of discs edge-on):
                // three frames each, the last one's surface
                let top = Camera::new([0.16, 0.62, 0.001], [0.16, 0.0, 0.0], [0.0, 0.0, 1.0], width, height);
                let edge = Camera::new([0.75, 0.035, 0.05], [0.10, 0.01, 0.0], [0.0, 1.0, 0.0], width, height);
                let mut f = base;
                for (name, view) in [("top", &top), ("edge", &edge)] {
                    for _ in 0..3 {
                        frame_boxes(&mut warp, &heap, owners, table.GetGPUVirtualAddress(), tlas.GetGPUVirtualAddress(), f, &[], characters, view);
                        std::thread::sleep(std::time::Duration::from_secs_f64(1.0 / fps));
                        f += 1;
                    }
                    let (_, _, a, b) = read_surface(&warp);
                    write_images(&dir, &format!("ampm_ledge_{name}"), view, &a, &b, &floor_behind(view.eye), [0.3, 0.8, -0.5], &[MILK, MILK]);
                }
            }
            assert_eq!(lq_destroy(), LQ_OK);
            warp.run();
            println!("ledge restarts: after destroy {} {:.0} MB", restart + 1, vram(&warp));
        }
        warp.check("ampm ledge destroy");
        assert!(failed.is_empty(), "ampm ledge: {}", failed.join("; "));
    }
}
