//! LIQUID_ONLY=ooze (design section 60): a slow ooze from inside a body clings to it. A live test of vaginal mucus
//! (2 mL over 4 s at 25 mm/s from an emitter in the body's cleft): it barely stuck; standing, it mostly dripped away, the log's
//! fastest 3.5 - 4 m/s, a fall from the crotch to the floor. A body (a closed box 10 x 40 x 10 cm, its bottom 0.5 m over the
//! floor), the emitter 5 mm inside its side, oozing out through it (+x) at 25 mm/s, 0.5 mL/s for 4 s; mucus as body-fluids.yaml
//! has it (rho 1012, Cross 1100 / 0.005 Pa s, K 10 s, n 0.88, yield stress 30 Pa; surface tension 0.05 N/m). What physics says:
//! at a Weber number rho v^2 D / gamma of 0.06 a liquid drips from an orifice rather than jets (the jet leaves past ~4: its
//! momentum against the surface tension round the orifice); a dripping liquid wets the orifice's rim and gathers there, and a
//! gel with a 30 Pa yield stress holds on a vertical wall up to tau_y / (rho g) = 3 mm thick. Printed after 4 and 6 s: the
//! liquid on the body, in the air, on the floor, the fastest particle. None of it may reach the floor, and nothing may move
//! faster than a fall along the body's side. Before: 7 of the columns fell to the floor at 3.7 m/s (on the graphics card as
//! in the game). On the graphics card: WARP loses a few columns' surfaces a frame here (its descriptor fetches for inactive
//! lanes, docs/liquid/Rust宿主.md section 8), and they slide off.

use crate::common::*;
use crate::edge::slab;
use crate::view::*;
use kks_liquid::gpu::counter;
use kks_liquid::state::{MS_COUNT, STAT_COUNT};
use kks_liquid::*;

const FLOOR: i32 = 90;
const BODY: i32 = 91;

pub fn a_slow_ooze_clings() {
    unsafe {
        let mut warp = Warp::new();
        let heap = BridgeHeap::new(&warp.dev);
        let f = 2.0f32;
        let floor = Mesh::new(&warp, &heap, 0, vec![-f, 0.0, -f, f, 0.0, -f, f, 0.0, f, -f, 0.0, f], [0.0, 1.0, 0.0], vec![0, 2, 1, 0, 3, 2], vec![0.0, 0.0, 1.0, 0.0, 1.0, 1.0, 0.0, 1.0]);
        // the body: x, z within 5 cm of 0, y 0.5 .. 0.9
        let (p, ix, uv) = slab([0.0, 0.7, 0.0], [0.05, 0.2, 0.05]);
        let body = Mesh::new(&warp, &heap, 1, p, [1.0, 0.0, 0.0], ix, uv);
        let (floor_blas, _s0) = warp.blas(floor.gpu_positions.GetGPUVirtualAddress(), 4, 12, Some((floor.gpu_indices.GetGPUVirtualAddress(), 6)));
        let (body_blas, _s1) =
            warp.blas(body.gpu_positions.GetGPUVirtualAddress(), (body.positions.len() / 3) as u32, 12, Some((body.gpu_indices.GetGPUVirtualAddress(), body.indices.len() as u32)));
        let identity = [1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0];
        let (tlas, _scratch, _instances) = warp.tlas_many(&[(&floor_blas, 0, 0x04, identity), (&body_blas, 1, 0x01, identity)]);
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
        let owners = [floor.owner(FLOOR, 0), body.owner(BODY, 1)];
        std::env::set_var("LIQUID_DUMP", "1");
        assert_eq!(lq_create(&heap.create_info(&warp)), LQ_OK);
        assert_eq!(lq_set_mesh(BODY, 1, -1), LQ_OK); // closed
        let mut settings = [0.0f32; 23];
        settings[..18].copy_from_slice(&[1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 30.0, 200.0, -50.0, 0.05, 0.8, 1.0, 0.0, 1.0, 1.0]);
        settings[18] = 1.0;
        settings[19] = 1.5;
        settings[20] = 65536.0;
        settings[22] = 1.0;
        assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
        let mucus: [f32; 18] = [1012.0, 1100.0, 0.005, 10.0, 0.88, 0.05, 0.0, 0.0, 0.0, 0.0, 0.9, 0.9, 0.85, 1.0, 0.0, 1.5, 30.0, 0.03];
        assert_eq!(lq_set_type(1, mucus.as_ptr(), 18), LQ_OK);
        let skin = [95.0f32, 65.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0];
        assert_eq!(lq_set_wetting(0, skin.as_ptr(), 8), LQ_OK);
        let cam = Camera::new([0.3, 0.7, -0.3], [0.05, 0.6, 0.0], [0.0, 1.0, 0.0], 256, 256);
        let character = [-0.06f32, 0.49, -0.06, 0.06, 0.91, 0.06];
        let fps = test_fps().round() as i32;
        let mut stats = [0i32; STAT_COUNT];
        let mut ms = [0f32; MS_COUNT];
        let (mut fastest, mut pushed) = (0i32, 0i64);
        let mut left = [0i64; 5]; // let go: all, at an edge, pulled off, inside, its surface lost; the frame it first happened
        let mut first_fall = -1i32;
        let mut result = (0.0f64, 0.0f64, 0.0f64);
        for frame in 0..6 * fps {
            let mut e = [0.0f32; 16];
            e[0] = 14.0;
            e[1] = 1.0;
            e[2..5].copy_from_slice(&[0.045, 0.7, 0.0]);
            e[5..8].copy_from_slice(&[1.0, 0.0, 0.0]);
            e[8] = 0.0005;
            e[9] = 0.025;
            e[14] = 1.5;
            e[15] = 4.0;
            frame_boxes(&mut warp, &heap, &owners, table.GetGPUVirtualAddress(), tlas.GetGPUVirtualAddress(), frame, &e, &character, &cam);
            assert_eq!(lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32), 1);
            fastest = fastest.max(stats[counter::FASTEST]);
            pushed += i64::from(stats[counter::PUSHED]);
            left[0] += i64::from(stats[counter::DETACHED]);
            left[1] += i64::from(stats[counter::DETACH_EDGE]);
            left[2] += i64::from(stats[counter::DETACH_PULLED]);
            left[3] += i64::from(stats[counter::DETACH_INSIDE]);
            left[4] += i64::from(stats[counter::DETACH_LOST]);
            if first_fall < 0 && stats[counter::FASTEST] > 1000 {
                first_fall = frame;
            }
            // LIQUID_OOZE_TRACE: a frame with anything past 0.3 m/s, its fastest particles and what drives them
            if std::env::var("LIQUID_OOZE_TRACE").is_ok() && stats[counter::FASTEST] > 300 {
                let mut all: Vec<_> = [0, 1].iter().flat_map(|&l| dump(l)).collect();
                all.sort_by(|a, b| (b[10] * b[10] + b[11] * b[11] + b[12] * b[12]).partial_cmp(&(a[10] * a[10] + a[11] * a[11] + a[12] * a[12])).unwrap());
                for q in all.iter().take(3) {
                    println!(
                        "ooze frame {frame}: state {} at ({:.4}, {:.4}, {:.4}) v ({:.3}, {:.3}, {:.3}) mass {:.2} d^3, H {:.2} mm, open {}, layer accel ({:.1}, {:.1}, {:.1}), mesh {}",
                        q[3], q[0], q[1], q[2], q[10], q[11], q[12], q[4] / (1012.0 * 1.5e-3f32.powi(3)), q[5] * 1e3, q[6], q[7], q[8], q[9], q[14]
                    );
                }
            }
            if first_fall < 0 || frame <= first_fall + 1 {
                // the first liquid off the body: where it is, how fast, what it touched (once, while it starts to fall)
                let free: Vec<_> = [0, 1].iter().flat_map(|&l| dump(l)).filter(|q| q[3] == 1.0 && q[1] > 0.05).collect();
                if !free.is_empty() && std::env::var("LIQUID_OOZE_TRACE").is_ok() {
                    for q in free.iter().take(4) {
                        println!(
                            "ooze frame {frame}: free at ({:.4}, {:.4}, {:.4}) v ({:.3}, {:.3}, {:.3}) mass {:.2} uL-equiv, H {:.2} mm, open {}, mesh {}",
                            q[0], q[1], q[2], q[10], q[11], q[12], q[4] / 1012.0 * 1e9, q[5] * 1e3, q[6], q[14]
                        );
                    }
                }
            }
            if frame + 1 == 4 * fps || frame + 1 == 6 * fps {
                // volumes (mL): the layer's columns gather what coalesces into them
                let all: Vec<_> = [0, 1].iter().flat_map(|&l| dump(l)).collect();
                let ml = |keep: &dyn Fn(&[f32; kks_liquid::system::DUMP_FLOATS]) -> bool| -> f64 {
                    all.iter().filter(|q| keep(q)).map(|q| f64::from(q[4]) / 1012.0 * 1e6).sum()
                };
                let on_body = ml(&|q| q[3] == 2.0 && q[14] == BODY as f32);
                let on_floor = ml(&|q| q[1] < 0.05);
                let in_air = ml(&|q| q[3] == 1.0 && q[1] >= 0.05);
                let lowest = all.iter().filter(|q| q[3] == 2.0 && q[14] == BODY as f32).map(|q| q[1]).fold(1.0f32, f32::min);
                println!(
                    "ooze {:.0} s: {} particles; {on_body:.2} mL on the body (its lowest {:.1} cm under the outlet), {in_air:.2} mL in the air, {on_floor:.2} mL on the floor; fastest {fastest} mm/s (past 1 m/s first at frame {first_fall}), {pushed} pushed out; let go {} ({} at an edge, {} pulled off, {} inside, {} lost their surface)",
                    f64::from(frame + 1) / f64::from(fps),
                    all.len(),
                    (0.7 - lowest) * 100.0,
                    left[0],
                    left[1],
                    left[2],
                    left[3],
                    left[4]
                );
                result = (on_body, in_air, on_floor);
            }
        }
        let (on_body, _in_air, on_floor) = result;
        assert!(on_floor < 0.05 * (on_body + on_floor), "the ooze dripped: {on_floor:.2} mL on the floor, {on_body:.2} mL on the body");
        // a fall along the body's side, 0.4 m: 2.8 m/s
        assert!(fastest < 2800, "a particle at {fastest} mm/s");
        assert_eq!(lq_destroy(), LQ_OK);
        assert_eq!(warp.check("after destroy"), 0);
    }
}
