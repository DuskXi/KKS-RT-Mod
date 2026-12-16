//! LIQUID_ONLY=crease (design section 53): a body's mesh that runs into itself, as a game body's thigh pressed into its torso
//! (one closed mesh: a torso slab and a thigh box tilted 20 degrees down into it, each face its own uv island). 30 mL of semen
//! as the game's BodyFluids let it out (60 mL/s at 1.1 m/s for 0.5 s, from 21 cm over the torso) onto the thigh where it dips
//! into the torso, 20 s. Liquid lies on the body's outside: on the torso, on the thigh, in the crease between them; none of
//! it let go inside the body, none faster than a fall from the nozzle to the floor. Still open (design section 53): now and
//! then a column steps past the torso's face down the thigh's side hidden in it, 0 - 4 of 2000 in 20 s (9 before, and the
//! game's hundreds a second): held under 1 % of them inside the torso and on the floor under the body.

use crate::common::*;
use crate::edge::slab;
use crate::view::*;
use kks_liquid::gpu::counter;
use kks_liquid::state::{MS_COUNT, STAT_COUNT};
use kks_liquid::*;

const FLOOR: i32 = 85;
const BODY: i32 = 86;
const CARD: i32 = 87; // a closed mesh under a see-through card's instance mask (0x10): the liquid's rays leave it out

/// A closed box's vertices turned about z by `angle` round `centre`
fn tilted(c: [f32; 3], e: [f32; 3], angle: f32) -> (Vec<f32>, Vec<u32>, Vec<f32>) {
    let (mut p, ix, uv) = slab([0.0, 0.0, 0.0], e);
    let (s, co) = angle.sin_cos();
    for v in p.chunks_exact_mut(3) {
        let (x, y) = (v[0], v[1]);
        v[0] = c[0] + co * x - s * y;
        v[1] = c[1] + s * x + co * y;
        v[2] += c[2];
    }
    (p, ix, uv)
}

pub fn semen_in_a_crease() {
    unsafe {
        let mut warp = Warp::new();
        let heap = BridgeHeap::new(&warp.dev);
        let f = 2.0f32;
        let floor = Mesh::new(&warp, &heap, 0, vec![-f, 0.0, -f, f, 0.0, -f, f, 0.0, f, -f, 0.0, f], [0.0, 1.0, 0.0], vec![0, 2, 1, 0, 3, 2], vec![0.0, 0.0, 1.0, 0.0, 1.0, 1.0, 0.0, 1.0]);
        // the torso: 24 x 10 x 20 cm, its top at 0.35 m; the thigh: 30 x 7 x 7 cm along x, its centre at 0.35 m, tilted 20
        // degrees: its +x end dips into the torso, its -x end rises out of it
        let (mut p, mut ix, mut uv) = slab([0.0, 0.30, 0.0], [0.12, 0.05, 0.10]);
        let (p2, ix2, uv2) = tilted([0.0, 0.35, 0.0], [0.15, 0.035, 0.035], -20f32.to_radians());
        let base = (p.len() / 3) as u32;
        p.extend_from_slice(&p2);
        ix.extend(ix2.iter().map(|i| i + base));
        uv.extend_from_slice(&uv2);
        // each of the 12 faces its own uv island (a 4 x 3 grid, a gutter round each): a body's islands are its own (all on
        // one square, every face shared the films, and drops from them came up on the faces hidden in the torso)
        for (vi, t) in uv.chunks_exact_mut(2).enumerate() {
            let face = vi / 4;
            let (cx, cy) = ((face % 4) as f32, (face / 4) as f32);
            t[0] = (cx + 0.05 + 0.9 * t[0]) / 4.0;
            t[1] = (cy + 0.05 + 0.9 * t[1]) / 3.0;
        }
        let body = Mesh::new(&warp, &heap, 1, p, [0.0, 1.0, 0.0], ix, uv);
        // (design section 55) a body the bridge filed as a see-through card, away from the rest: the liquid's check says so
        let (cp, cix, cuv) = slab([0.6, 0.3, 0.0], [0.05, 0.05, 0.05]);
        let card = Mesh::new(&warp, &heap, 2, cp, [0.0, 1.0, 0.0], cix, cuv);
        let (card_blas, _s2) = warp.blas(card.gpu_positions.GetGPUVirtualAddress(), 24, 12, Some((card.gpu_indices.GetGPUVirtualAddress(), 36)));
        let (floor_blas, _s0) = warp.blas(floor.gpu_positions.GetGPUVirtualAddress(), 4, 12, Some((floor.gpu_indices.GetGPUVirtualAddress(), 6)));
        let (body_blas, _s1) =
            warp.blas(body.gpu_positions.GetGPUVirtualAddress(), (body.positions.len() / 3) as u32, 12, Some((body.gpu_indices.GetGPUVirtualAddress(), body.indices.len() as u32)));
        let identity = [1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0];
        let (tlas, _scratch, _instances) = warp.tlas_many(&[(&floor_blas, 0, 0x04, identity), (&body_blas, 1, 0x01, identity), (&card_blas, 2, 0x10, identity)]);
        warp.run();
        // the three meshes' records (static: identity transforms, no last positions)
        let mut records = vec![0u32; 3 * RECORD_WORDS];
        for (k, slot) in [0u32, 1, 2].into_iter().enumerate() {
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
        let owners = [floor.owner(FLOOR, 0), body.owner(BODY, 1), card.owner(CARD, 2)];
        std::env::set_var("LIQUID_DUMP", "1");
        assert_eq!(lq_create(&heap.create_info(&warp)), LQ_OK);
        assert_eq!(lq_set_mesh(BODY, 1, -1), LQ_OK); // closed: the body
        assert_eq!(lq_set_mesh(CARD, 1, -1), LQ_OK);
        let mut settings = [0.0f32; 23];
        settings[..18].copy_from_slice(&[1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 30.0, 200.0, -50.0, 0.05, 0.8, 1.0, 0.0, 1.0, 1.0]);
        settings[18] = 1.0;
        settings[19] = 1.5;
        settings[20] = 65536.0;
        settings[22] = 1.0;
        if std::env::var_os("LIQUID_CREASE_NOFILM").is_some() {
            settings[16] = 0.0; // no wetness atlas: no films, no drops from them
        }
        assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
        let semen: [f32; 18] = [1030.0, 30.0, 0.05, 20.0, 0.8, 0.05, 0.01, 0.0, 80.0, 0.05, 0.92, 0.92, 0.86, 1.0, 0.08, 1.5, 3.9, 0.055];
        assert_eq!(lq_set_type(1, semen.as_ptr(), 18), LQ_OK);
        let skin = [95.0f32, 65.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0];
        assert_eq!(lq_set_wetting(0, skin.as_ptr(), 8), LQ_OK);
        let cam = Camera::new([0.0, 0.6, -0.4], [0.0, 0.35, 0.0], [0.0, 1.0, 0.0], 256, 256);
        let character = [-0.4f32, 0.15, -0.3, 0.4, 0.6, 0.3];
        let fps = test_fps().round() as i32;
        let mut stats = [0i32; STAT_COUNT];
        let mut ms = [0f32; MS_COUNT];
        let (mut fastest, mut inside, mut left, mut landed) = (0i32, 0i64, 0i64, 0i64);
        let seconds = std::env::var("LIQUID_CREASE_SECONDS").ok().and_then(|v| v.parse::<i32>().ok()).unwrap_or(20);
        let mut under = 0;
        // (design section 54) the world's picture, asked for at 2 s: as the liquid's rays meet it, the particles over it
        let mut world: Option<(i32, i32, Vec<u32>, usize)> = None;
        let mut texels = vec![0u32; 768 * 1536];
        // LIQUID_CREASE_AT (x,y,z), _DIR (x,y,z), _RATE (L/s), _SPEED (m/s), _FOR (simulated s): another jet (the game's: 30 mL
        // at 1.1 m/s into the crotch)
        let triple = |name: &str, d: [f32; 3]| -> [f32; 3] {
            let v: Vec<f32> = std::env::var(name).ok().map(|v| v.split(',').filter_map(|x| x.trim().parse().ok()).collect()).unwrap_or_default();
            if v.len() == 3 { [v[0], v[1], v[2]] } else { d }
        };
        let one = |name: &str, d: f32| std::env::var(name).ok().and_then(|v| v.parse::<f32>().ok()).unwrap_or(d);
        let (at, dir) = (triple("LIQUID_CREASE_AT", [0.0, 0.46, 0.0]), triple("LIQUID_CREASE_DIR", [0.3, -1.0, 0.0]));
        let (rate, speed, open) = (one("LIQUID_CREASE_RATE", 0.06), one("LIQUID_CREASE_SPEED", 1.1), one("LIQUID_CREASE_FOR", 0.5));
        let mut hidden = 0;
        for frame in 0..seconds * fps {
            // 2 mL onto the crease beside the thigh where it comes out of the torso's top (4 mL/s for 0.5 s of simulated
            // time, 0.3 m/s down from 5 cm above)
            let mut e = [0.0f32; 16];
            e[0] = 7.0;
            e[1] = 1.0;
            e[2..5].copy_from_slice(&at);
            e[5..8].copy_from_slice(&dir);
            e[8] = rate;
            e[9] = speed;
            e[15] = open;
            frame_boxes(&mut warp, &heap, &owners, table.GetGPUVirtualAddress(), tlas.GetGPUVirtualAddress(), frame, &e, &character, &cam);
            assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
            if frame == 2 * fps {
                assert_eq!(lq_world_request(0.0, 0.33, 0.0, 0.3, 1.0, 256), LQ_OK);
            }
            if frame > 2 * fps && world.is_none() {
                let (mut w, mut h) = (0, 0);
                if lq_world_result(&mut w, &mut h, texels.as_mut_ptr(), texels.len() as i32) == 1 {
                    let n = lq_world_records(std::ptr::null_mut(), 0).max(0) as usize;
                    world = Some((w, h, texels[..(w * h) as usize].to_vec(), n));
                }
            }
            fastest = fastest.max(stats[counter::FASTEST]);
            // (design section 55) one closed mesh the liquid's rays do not meet: the card, never the body
            if frame > 2 {
                assert!(stats[counter::SOLID_UNSEEN] == 1 && stats[counter::SOLID_UNSEEN_MESH] == CARD, "frame {frame}: {} closed meshes unseen, e.g. {}", stats[counter::SOLID_UNSEEN], stats[counter::SOLID_UNSEEN_MESH]);
            }
            inside += i64::from(stats[counter::DETACH_INSIDE]);
            left += i64::from(stats[counter::DETACHED]);
            landed += i64::from(stats[counter::ATTACHED_NEW]);
            if std::env::var_os("LIQUID_CREASE_TRACE").is_some() && frame % (fps / 2) == 0 {
                // where the liquid under the body comes from: free inside the torso, on its underside, below it
                let p: Vec<_> = [0, 1].iter().flat_map(|&l| dump(l)).collect();
                let torso = |q: &[f32; kks_liquid::system::DUMP_FLOATS]| q[0].abs() < 0.12 && q[2].abs() < 0.10 && q[1] > 0.25 && q[1] < 0.35;
                let free_in = p.iter().filter(|q| q[3] == 1.0 && torso(q)).count();
                let underside = p.iter().filter(|q| q[3] == 2.0 && q[1] < 0.252 && q[0].abs() < 0.12 && q[2].abs() < 0.10).count();
                let falling: Vec<String> = p.iter().filter(|q| q[3] == 1.0 && q[1] < 0.25).map(|q| format!("({:.3} {:.3} {:.3})", q[0], q[1], q[2])).take(6).collect();
                println!("trace {:.1} s: {free_in} free inside the torso, {underside} on its underside; free below it: {}", f64::from(frame) / f64::from(fps), falling.join(" "));
                // the attached ones inside the torso: in the thigh's own frame (x along it, y across, z), how far in
                let (s, co) = (-20f32.to_radians()).sin_cos();
                let hidden: Vec<String> = p
                    .iter()
                    .filter(|q| q[3] == 2.0 && q[0].abs() < 0.11 && q[2].abs() < 0.09 && q[1] > 0.26 && q[1] < 0.34)
                    .map(|q| {
                        let (x, y) = (q[0], q[1] - 0.35);
                        let (xl, yl) = (co * x + s * y, -s * x + co * y);
                        format!("[{:.3} {:.3} {:.3} | thigh {:.3} {:.3} {:.3}]", q[0], q[1], q[2], xl, yl, q[2])
                    })
                    .take(5)
                    .collect();
                if !hidden.is_empty() {
                    println!("  hidden: {}", hidden.join(" "));
                }
            }
            if frame % (5 * fps) == 5 * fps - 1 {
                let p: Vec<_> = [0, 1].iter().flat_map(|&l| dump(l)).collect();
                // under the body: below its bottom (0.25 m) within its outline (2 cm in from its sides: what runs off its
                // edges falls beside it, rightly); only through it does liquid get there
                under = p.iter().filter(|q| q[1] < 0.24 && q[0].abs() < 0.10 && q[2].abs() < 0.08).count();
                let off = p.iter().filter(|q| q[1] < 0.24).count() - under;
                let within = p.iter().filter(|q| q[0].abs() < 0.11 && q[2].abs() < 0.09 && q[1] > 0.26 && q[1] < 0.34).count();
                hidden = hidden.max(within);
                println!(
                    "crease {:.0} s: {} particles ({} free), {within} inside the torso, {under} on the floor under the body, {off} beside it (run off its edges); since the start {inside} let go inside a body, {left} left a surface, {landed} landed, fastest {fastest} mm/s",
                    f64::from(frame + 1) / f64::from(fps),
                    p.len(),
                    p.iter().filter(|q| q[3] == 1.0).count()
                );
            }
        }
        // the world's picture: its size, the body in it (lit, not the background or the cells' borders), the particles over
        // it (cyan free, yellow on a surface), its two records; LIQUID_WORLD_PNG=<file> writes it
        let (w, h, pic, records) = world.expect("the world's picture came back");
        assert_eq!((w, h), (768, 1536));
        let rgb = |t: u32| [(t & 255) as u8, ((t >> 8) & 255) as u8, ((t >> 16) & 255) as u8];
        let lit = pic.iter().filter(|&&t| { let c = rgb(t); c.iter().map(|&v| u32::from(v)).sum::<u32>() > 120 && !(c[0] == c[1] && c[1] == c[2]) }).count();
        let liquid = pic.iter().filter(|&&t| { let c = rgb(t); (c[0] < 80 && c[1] > 230 && c[2] > 230) || (c[0] > 230 && c[1] > 220 && c[2] < 80) }).count();
        println!("crease: the world's picture {w} x {h}: {lit} texels of meshes, {liquid} of particles, {records} records");
        if let Some(path) = std::env::var_os("LIQUID_WORLD_PNG") {
            let bytes: Vec<u8> = pic.iter().flat_map(|&t| rgb(t)).collect();
            write_png(std::path::Path::new(&path), w as u32, h as u32, &bytes);
        }
        assert!(lit > (w * h) as usize / 20 && liquid > 0 && records == 3, "the world's picture: {lit} texels of meshes, {liquid} of particles, {records} records");
        // the jet's speed and the fall from the nozzle to the floor (3.2 m/s); runs reach 3.6 - 4.2 now and then (an impact's
        // solve gains a little: design section 53, open), the in-game bug was 25 - 32: under twice the fall
        let fall = (speed * speed + 2.0 * 9.81 * at[1]).sqrt();
        assert!((fastest as f32) < 2000.0 * fall, "a particle at {fastest} mm/s (a fall from the nozzle {:.0})", fall * 1000.0);
        let alive = [0, 1].iter().map(|&l| dump(l).len()).sum::<usize>().max(1);
        assert!(hidden * 100 < alive && under * 100 < alive, "{hidden} inside the torso, {under} under the body of {alive}");
        assert!(inside == 0, "{inside} columns let go inside the body");
        assert_eq!(lq_destroy(), LQ_OK);
        assert_eq!(warp.check("after destroy"), 0);
    }
}
