//! KKS RT Bridge, the liquid line: the host of the GPU particle liquid (docs/liquid: the design, the interface, the Rust
//! host). The C ABI in native/kks_liquid.h; native/Liquid.h forwards the bridge's calls (RTBridge.cpp) and the C# exports
//! (RTB_Liquid*) to it. Linked into KKS_RTBridgeNative.dll as a static library. MIT.
//!
//! Threads: the render thread creates, records and destroys (lq_create / lq_record / lq_end_frame / lq_destroy); the C#
//! side sets everything from the main thread (lq_settings ... lq_get_rects) through one mutex (state.rs).
//!
//! Panics: every entry runs inside catch_unwind (the release profile keeps panic = "unwind": with "abort" one panic would
//! take the game down). A panic logs, returns LQ_PANIC (null for the two view getters) and turns the liquid off for good:
//! every later call but lq_destroy returns LQ_OFF; Liquid.h stops calling too. lq_destroy still releases everything.

pub mod abi;
pub mod ampm;
pub mod ampm_rt;
pub mod atlas;
pub mod film;
pub mod gpu;
pub mod mpm;
pub mod state;
pub mod system;

use std::ffi::c_void;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Mutex, MutexGuard};

use windows::core::Interface;
use windows::Win32::Graphics::Direct3D11::ID3D11Device5;
use windows::Win32::Graphics::Direct3D12::{ID3D12CommandQueue, ID3D12DescriptorHeap, ID3D12Device5, ID3D12GraphicsCommandList4};

use abi::{LqCreateInfo, LqFrame};
use gpu::{MAX_BOXES, MAX_EMITTERS};
use state::{log, Commit, Settings, PUBLISHED};
use system::System;

/// KKS_LIQUID_ABI_VERSION in kks_liquid.h
pub const ABI_VERSION: u32 = 2;

// status codes (LQ_* in kks_liquid.h)
pub const LQ_OK: i32 = 0;
pub const LQ_BAD_ARGUMENTS: i32 = -1;
pub const LQ_UNAVAILABLE: i32 = -2; // the system could not be made (logged)
pub const LQ_OFF: i32 = -3; // off since an earlier panic
pub const LQ_PANIC: i32 = -100; // a panic inside this call (logged): the liquid is off from now on

/// The render thread's system. The D3D objects in it are free-threaded (D3D12) or used only through the device (D3D11);
/// the mutex keeps one thread in it at a time.
struct Cell(Option<System>);
// SAFETY: see above; the raw pointers in System are mapped buffers owned by it
unsafe impl Send for Cell {}

static SYSTEM: Mutex<Cell> = Mutex::new(Cell(None));
/// A panic inside: the liquid stays off until the bridge shuts down (its resources are released then, when the GPU is done)
static BROKEN: AtomicBool = AtomicBool::new(false);

fn system() -> MutexGuard<'static, Cell> {
    SYSTEM.lock().unwrap_or_else(|e| e.into_inner())
}

/// Runs an entry: LQ_OFF without running it once broken, `on_panic` (logged, the liquid off for good) if it panics
fn guard<R>(what: &str, off: R, on_panic: R, f: impl FnOnce() -> R) -> R {
    if BROKEN.load(Ordering::Acquire) {
        return off;
    }
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(r) => r,
        Err(payload) => {
            let why = payload
                .downcast_ref::<&str>()
                .map(|s| s.to_string())
                .or_else(|| payload.downcast_ref::<String>().cloned())
                .unwrap_or_else(|| "?".into());
            BROKEN.store(true, Ordering::Release);
            PUBLISHED.system.store(false, Ordering::Relaxed);
            log(&format!("liquid: internal error in {what} ({why}): the liquid is off (the bridge goes on)"));
            on_panic
        }
    }
}

/// count floats at p (nothing when null or count <= 0)
unsafe fn floats<'a>(p: *const f32, count: i32) -> &'a [f32] {
    if p.is_null() || count <= 0 {
        &[]
    } else {
        // SAFETY: the caller hands count floats
        unsafe { std::slice::from_raw_parts(p, count as usize) }
    }
}

// ---- the bridge's calls (render thread)

#[no_mangle]
pub extern "C" fn lq_abi_version() -> u32 {
    ABI_VERSION
}

/// LQ_OK ready; LQ_BAD_ARGUMENTS; LQ_UNAVAILABLE the system could not be made (logged; the liquid stays off)
///
/// # Safety
/// `info` points to a filled LqCreateInfo whose devices, queue and heap stay alive until lq_destroy.
#[no_mangle]
pub unsafe extern "C" fn lq_create(info: *const LqCreateInfo) -> i32 {
    guard("lq_create", LQ_OFF, LQ_PANIC, || {
        // SAFETY: the caller's struct
        let Some(info) = (unsafe { info.as_ref() }) else {
            return LQ_BAD_ARGUMENTS;
        };
        if (info.struct_size as usize) < std::mem::size_of::<LqCreateInfo>() {
            return LQ_BAD_ARGUMENTS;
        }
        state::set_callbacks(info.log, info.track_memory);
        // SAFETY: borrowed COM pointers from the bridge; cloned (AddRef) to keep them until lq_destroy
        let (dev12, dev11, queue, heap) = unsafe {
            (
                ID3D12Device5::from_raw_borrowed(&info.dev12).cloned(),
                ID3D11Device5::from_raw_borrowed(&info.dev11).cloned(),
                ID3D12CommandQueue::from_raw_borrowed(&info.queue).cloned(),
                ID3D12DescriptorHeap::from_raw_borrowed(&info.heap).cloned(),
            )
        };
        let (Some(dev12), Some(heap)) = (dev12, heap) else {
            return LQ_BAD_ARGUMENTS;
        };
        let mut cell = system();
        cell.0 = None; // a second create replaces the first
        PUBLISHED.system.store(false, Ordering::Relaxed);
        match System::create(dev12, dev11, queue.as_ref(), heap, info.descriptor_size, info.layout) {
            Some(s) => {
                cell.0 = Some(s);
                PUBLISHED.system.store(true, Ordering::Relaxed);
                LQ_OK
            }
            None => LQ_UNAVAILABLE,
        }
    })
}

/// One frame, after the top level is built and before the ray tracing passes (see system.rs)
///
/// # Safety
/// `frame` points to a filled LqFrame; its command list is open, its owners and their arrays live for the call.
#[no_mangle]
pub unsafe extern "C" fn lq_record(frame: *const LqFrame) -> i32 {
    guard("lq_record", LQ_OFF, LQ_PANIC, || {
        // SAFETY: the caller's struct and its borrowed COM pointers
        let Some(frame) = (unsafe { frame.as_ref() }) else {
            return LQ_BAD_ARGUMENTS;
        };
        let (Some(list), Some(heap)) = (unsafe { ID3D12GraphicsCommandList4::from_raw_borrowed(&frame.list) }, unsafe {
            ID3D12DescriptorHeap::from_raw_borrowed(&frame.heap)
        }) else {
            return LQ_BAD_ARGUMENTS;
        };
        if let Some(s) = system().0.as_mut() {
            s.record(frame, list, heap);
        }
        LQ_OK
    })
}

/// After the bridge's ray tracing passes, before the command list closes
///
/// # Safety
/// `list` is the frame's open ID3D12GraphicsCommandList4.
#[no_mangle]
pub unsafe extern "C" fn lq_end_frame(list: *mut c_void) -> i32 {
    guard("lq_end_frame", LQ_OFF, LQ_PANIC, || {
        // SAFETY: a borrowed COM pointer
        let Some(list) = (unsafe { ID3D12GraphicsCommandList4::from_raw_borrowed(&list) }) else {
            return LQ_BAD_ARGUMENTS;
        };
        if let Some(s) = system().0.as_mut() {
            s.end_frame(list);
        }
        LQ_OK
    })
}

/// (section 85) AMPM's statistics for the checks: particles, blocks, substeps of the last chunk, its step (s), the fastest
/// particle (m/s), how far behind the game (s), particles gone, chunks, the lowest particle (world height), the chunk's
/// time (ms), the block pool's overflow, the volume (mL), the last snapshot's brick requests, the bricks taken so far,
/// the bridge's frames that asked for a snapshot, those that drew one, the brick builds. 1 when AMPM runs, 0 otherwise.
///
/// # Safety
/// `out` holds `n` floats.
#[no_mangle]
pub unsafe extern "C" fn lq_ampm_stats(out: *mut f32, n: i32) -> i32 {
    guard("lq_ampm_stats", 0, LQ_PANIC, || {
        let Some(st) = system().0.as_ref().and_then(|s| s.ampm_stats()) else {
            return 0;
        };
        let v = [
            st.particles as f32,
            st.blocks as f32,
            st.substeps as f32,
            st.dt,
            st.vmax,
            st.behind as f32,
            st.killed as f32,
            st.chunks as f32,
            st.lowest,
            st.chunk_ms as f32,
            st.pool_overflow as f32,
            (st.volume * 1e6) as f32,
            st.requests as f32,
            st.bricks_taken as f32,
            st.frames as f32,
            st.frames_drawn as f32,
            st.bricks_built as f32,
            // (2026-11-18, the ledger, mL) poured by the game's clock, owed, laid outside the box, gone past its faces,
            // handed on as film
            st.poured_ml as f32,
            st.owed_ml as f32,
            st.outside_ml as f32,
            st.gone_ml as f32,
            st.film_ml as f32,
            st.full_ml as f32,
        ];
        if !out.is_null() {
            for (i, x) in v.iter().take(n.max(0) as usize).enumerate() {
                unsafe { *out.add(i) = *x };
            }
        }
        1
    })
}

/// After the bridge waited for the GPU: everything released (also after a panic)
#[no_mangle]
pub extern "C" fn lq_destroy() -> i32 {
    PUBLISHED.system.store(false, Ordering::Relaxed);
    let result = catch_unwind(AssertUnwindSafe(|| {
        let old = system().0.take();
        drop(old);
    }));
    if result.is_err() {
        BROKEN.store(true, Ordering::Release);
        log("liquid: internal error in lq_destroy: the liquid is off (the bridge goes on)");
        return LQ_PANIC;
    }
    LQ_OK
}

// ---- the C# side's calls (main thread): the same arguments as the RTB_Liquid* exports (docs/liquid: the interface)

/// # Safety
/// `values` holds `count` floats.
#[no_mangle]
pub unsafe extern "C" fn lq_settings(values: *const f32, count: i32) -> i32 {
    guard("lq_settings", LQ_OFF, LQ_PANIC, || match Settings::from_values(unsafe { floats(values, count) }) {
        Some(s) => {
            state::shared().settings = s;
            LQ_OK
        }
        None => LQ_BAD_ARGUMENTS,
    })
}

/// # Safety
/// `values` holds `count` floats.
#[no_mangle]
pub unsafe extern "C" fn lq_set_type(index: i32, values: *const f32, count: i32) -> i32 {
    guard("lq_set_type", LQ_OFF, LQ_PANIC, || {
        state::shared().set_type(index, unsafe { floats(values, count) });
        LQ_OK
    })
}

/// # Safety
/// `values` holds `count` floats.
#[no_mangle]
pub unsafe extern "C" fn lq_set_wetting(index: i32, values: *const f32, count: i32) -> i32 {
    guard("lq_set_wetting", LQ_OFF, LQ_PANIC, || {
        state::shared().set_wetting(index, unsafe { floats(values, count) });
        LQ_OK
    })
}

/// (2026-12-14) a mesh's own measure for its wetness rectangle: how much of the uv square its triangles cover, and the
/// rectangle's side against the plain rule's. Before the mesh first gets its rectangle (later: at the next packing)
#[no_mangle]
pub extern "C" fn lq_set_mesh_density(mesh: i32, cover: f32, scale: f32) -> i32 {
    guard("lq_set_mesh_density", LQ_OFF, LQ_PANIC, || {
        if mesh != 0 && cover.is_finite() && scale.is_finite() {
            let mut shared = state::shared();
            if shared.mesh_density.len() > 65536 {
                shared.mesh_density.clear();
            }
            shared.mesh_density.insert(mesh, (cover.clamp(0.01, 1.0), scale.clamp(0.25, 4.0)));
        }
        LQ_OK
    })
}

#[no_mangle]
pub extern "C" fn lq_set_mesh(mesh: i32, flags: i32, profile: i32) -> i32 {
    guard("lq_set_mesh", LQ_OFF, LQ_PANIC, || {
        state::shared().set_mesh(mesh, flags, profile);
        LQ_OK
    })
}

/// (2026-11-17) the meshes (renderer ids) whose pose this frame is no motion from the last - an animator switched state with
/// no blend - for this frame's records (RecordInfo.y 0x800: the liquid takes no velocity from them); every frame, 0 none
#[no_mangle]
pub extern "C" fn lq_surface_jumps(ids: *const i32, count: i32) -> i32 {
    guard("lq_surface_jumps", LQ_OFF, LQ_PANIC, || {
        let mut shared = state::shared();
        shared.surface_jumps.clear();
        if !ids.is_null() && count > 0 {
            // SAFETY: the caller gives count ids
            let ids = unsafe { std::slice::from_raw_parts(ids, count.min(65536) as usize) };
            shared.surface_jumps.extend(ids.iter().copied().filter(|&id| id != 0));
        }
        LQ_OK
    })
}

/// Diagnostics (design section 47): how many of the last frame's records were the mesh's (0: the liquid does not collide
/// with it: it is not in the traced world)
/// (design section 54) a picture of the liquid's world: centre (m), the characters' and the room's half extents (m), a cell's
/// size in texels (128 - 1024). Drawn the next frame, ready a few frames later (lq_world_result)
#[no_mangle]
pub extern "C" fn lq_world_request(cx: f32, cy: f32, cz: f32, extent: f32, room: f32, cell: i32) -> i32 {
    guard("lq_world_request", LQ_OFF, LQ_PANIC, || {
        state::shared().world_request = Some(([cx, cy, cz], extent, room, cell.max(0) as u32));
        LQ_OK
    })
}

/// The picture once it is ready: its size, RGBA8 texels into `texels` (width x height of them; then it is gone). 1 written, 0
/// not yet, -2 `capacity` too small (the size given all the same)
///
/// # Safety
/// The pointers are null or writable; `texels` holds `capacity` u32.
#[no_mangle]
pub unsafe extern "C" fn lq_world_result(width: *mut i32, height: *mut i32, texels: *mut u32, capacity: i32) -> i32 {
    guard("lq_world_result", 0, LQ_PANIC, || {
        let mut shared = state::shared();
        let Some((w, h, data, _)) = shared.world_result.as_ref() else {
            return 0;
        };
        unsafe {
            if let Some(o) = width.as_mut() {
                *o = *w as i32;
            }
            if let Some(o) = height.as_mut() {
                *o = *h as i32;
            }
        }
        if texels.is_null() || (capacity as usize) < data.len() {
            return -2;
        }
        unsafe { std::ptr::copy_nonoverlapping(data.as_ptr(), texels, data.len()) };
        if let Some(r) = shared.world_result.as_mut() {
            r.2 = Vec::new(); // the texels taken; the records stay for lq_world_records
        }
        1
    })
}

/// The records the last picture showed, 8 ints each: mesh id, flags (bits 0 - 4 the wetting profile, 8 closed, 9 a
/// character's, 10 passed through), the record's kind, mesh slot, room, triangles, material id, record index. How many
///
/// # Safety
/// `out` holds `capacity` ints.
#[no_mangle]
pub unsafe extern "C" fn lq_world_records(out: *mut i32, capacity: i32) -> i32 {
    guard("lq_world_records", 0, LQ_PANIC, || {
        let shared = state::shared();
        let Some((_, _, _, records)) = shared.world_result.as_ref() else {
            return 0;
        };
        let n = records.len().min(capacity.max(0) as usize / 8);
        if !out.is_null() {
            let out = unsafe { std::slice::from_raw_parts_mut(out, n * 8) };
            for (k, r) in records.iter().take(n).enumerate() {
                out[k * 8..k * 8 + 8].copy_from_slice(r);
            }
        }
        records.len() as i32
    })
}

/// Diagnostics (design section 48): the flags the native side holds for a mesh (bit 0 closed, bit 1 passed through), -1 none
#[no_mangle]
pub extern "C" fn lq_mesh_flags(mesh: i32) -> i32 {
    guard("lq_mesh_flags", LQ_OFF, LQ_PANIC, || state::shared().mesh_flags.get(&mesh).map_or(-1, |&f| (f & 3) as i32))
}

#[no_mangle]
pub extern "C" fn lq_mesh_records(mesh: i32) -> i32 {
    guard("lq_mesh_records", LQ_OFF, LQ_PANIC, || state::shared().mesh_records.get(&mesh).map_or(0, |&n| n.min(0x7FFF_FFFF) as i32))
}

#[no_mangle]
pub extern "C" fn lq_set_material(material: i32, profile: i32) -> i32 {
    guard("lq_set_material", LQ_OFF, LQ_PANIC, || {
        state::shared().set_material(material, profile);
        LQ_OK
    })
}

/// # Safety
/// `emitters` holds `emitter_count` x 16 floats, `boxes` `box_count` x 6.
#[no_mangle]
pub unsafe extern "C" fn lq_commit(frame: i32, time: f64, emitter_count: i32, emitters: *const f32, box_count: i32, boxes: *const f32) -> i32 {
    guard("lq_commit", LQ_OFF, LQ_PANIC, || {
        if emitter_count < 0 || box_count < 0 || (emitter_count > 0 && emitters.is_null()) || (box_count > 0 && boxes.is_null()) {
            return LQ_BAD_ARGUMENTS;
        }
        let e = unsafe { floats(emitters, emitter_count.min(MAX_EMITTERS as i32) * 16) };
        let b = unsafe { floats(boxes, box_count.min(MAX_BOXES as i32) * 6) };
        match Commit::from_values(frame, time, e, b) {
            Some(c) => {
                state::shared().commit(c);
                LQ_OK
            }
            None => LQ_BAD_ARGUMENTS,
        }
    })
}

#[no_mangle]
pub extern "C" fn lq_clear() -> i32 {
    guard("lq_clear", LQ_OFF, LQ_PANIC, || {
        state::shared().clear_requested = true;
        LQ_OK
    })
}

/// (2026-11-18) Everything the liquid holds back to a scene just entered: the particles as lq_clear has them go, and also
/// the wetness atlas (its films, soaked and residue, its rectangles: made anew), the volume ledger, the liquid's clocks, the
/// emitters' last places, what the frames before read back, the AMPM worker's seed and jet widths. lq_clear keeps the atlas
/// (its films stay, as if let out); the next frame does the reset
#[no_mangle]
pub extern "C" fn lq_reset() -> i32 {
    guard("lq_reset", LQ_OFF, LQ_PANIC, || {
        let mut s = state::shared();
        s.clear_requested = true;
        s.reset_requested = true;
        LQ_OK
    })
}

/// counts (state::STAT_COUNT): the GPU's counters as in Liquid.hlsl (both layers together), then substeps last frame (the
/// coarse layer's), frames simulated, active, unused, the liquid's video memory and its system memory in KB, the fine
/// layer's living particles and its substeps last frame, the liquid type of the atlas' turbid film; ms (state::MS_COUNT): total, frame start, sort, solve, collisions,
/// viscosity, debug, the wetness atlas, the fine layer. 1 written; 0 there is no liquid system; LQ_OFF / LQ_PANIC.
///
/// # Safety
/// `counts` holds `count_capacity` ints, `ms` `ms_capacity` floats (either may be null).
#[no_mangle]
pub unsafe extern "C" fn lq_get_stats(counts: *mut i32, count_capacity: i32, ms: *mut f32, ms_capacity: i32) -> i32 {
    guard("lq_get_stats", LQ_OFF, LQ_PANIC, || {
        if !PUBLISHED.system.load(Ordering::Relaxed) {
            return 0;
        }
        if !counts.is_null() {
            for i in 0..(count_capacity.max(0) as usize).min(state::STAT_COUNT) {
                unsafe { *counts.add(i) = PUBLISHED.stats[i].load(Ordering::Relaxed) };
            }
        }
        if !ms.is_null() {
            for i in 0..(ms_capacity.max(0) as usize).min(state::MS_COUNT) {
                unsafe { *ms.add(i) = PUBLISHED.get_ms(i) };
            }
        }
        1
    })
}

/// The debug points' D3D11 view (null: none, or the liquid off) and its size
///
/// # Safety
/// `width` and `height` are null or writable.
#[no_mangle]
pub unsafe extern "C" fn lq_get_debug_view(width: *mut i32, height: *mut i32) -> *mut c_void {
    let null = std::ptr::null_mut();
    guard("lq_get_debug_view", null, null, || unsafe {
        if let Some(w) = width.as_mut() {
            *w = PUBLISHED.debug_width.load(Ordering::Relaxed);
        }
        if let Some(h) = height.as_mut() {
            *h = PUBLISHED.debug_height.load(Ordering::Relaxed);
        }
        PUBLISHED.debug_srv.load(Ordering::Relaxed)
    })
}

/// P2: lights 0 - 3 for the liquid surface's shadow rays: `count` floats, 12 a light (as Unity's shaders have them:
/// position or the direction towards it + type, colour + range, spot forward + cos of half its angle)
///
/// # Safety
/// `values` holds `count` floats (or is null with count 0).
#[no_mangle]
pub unsafe extern "C" fn lq_set_lights(values: *const f32, count: i32) -> i32 {
    guard("lq_set_lights", LQ_OFF, LQ_PANIC, || {
        if count < 0 || (count > 0 && values.is_null()) {
            return LQ_BAD_ARGUMENTS;
        }
        let v = unsafe { floats(values, count.min(48)) };
        state::shared().set_lights(v);
        LQ_OK
    })
}

/// P2: the liquid's surface (docs/liquid, the design, section 15): its first texture's D3D11 view (normal, distance,
/// thickness), the second's in `second` (light reach, type, flags) and their size; null while there is none
///
/// # Safety
/// `second`, `width` and `height` are null or writable.
#[no_mangle]
pub unsafe extern "C" fn lq_get_surface(second: *mut *mut c_void, width: *mut i32, height: *mut i32) -> *mut c_void {
    let null = std::ptr::null_mut();
    guard("lq_get_surface", null, null, || unsafe {
        if let Some(s) = second.as_mut() {
            *s = PUBLISHED.surface_b.load(Ordering::Relaxed);
        }
        if let Some(w) = width.as_mut() {
            *w = PUBLISHED.surface_width.load(Ordering::Relaxed);
        }
        if let Some(h) = height.as_mut() {
            *h = PUBLISHED.surface_height.load(Ordering::Relaxed);
        }
        PUBLISHED.surface_a.load(Ordering::Relaxed)
    })
}

/// Tests only (LIQUID_DUMP set when the system is created): the last frame's living particles of a layer (0 coarse, 1
/// fine, 2 the MPM solver's: design section 75), system::DUMP_FLOATS floats each (position, state, mass, the attached layer's height, its open contact line's
/// directions, the layer acceleration, the velocity). Call after the frame's fence. How many were written
///
/// # Safety
/// `out` holds `capacity` floats.
#[no_mangle]
pub unsafe extern "C" fn lq_debug_dump(layer: i32, out: *mut f32, capacity: i32) -> i32 {
    guard("lq_debug_dump", 0, 0, || {
        if out.is_null() || capacity <= 0 || layer < 0 {
            return 0;
        }
        let cell = system();
        let Some(s) = cell.0.as_ref() else {
            return 0;
        };
        let out = unsafe { std::slice::from_raw_parts_mut(out, capacity as usize) };
        s.dump(layer as usize, out) as i32
    })
}

/// P1: liquid put straight onto a mesh's surface: its uv rectangle (uv0, or uv1 for a room mesh with lightmap
/// coordinates), films in micrometres. LQ_OK queued, LQ_BAD_ARGUMENTS, -2 too many waiting
#[no_mangle]
pub extern "C" fn lq_deposit_surface(mesh: i32, u0: f32, v0: f32, u1: f32, v1: f32, clear: f32, turbid: f32) -> i32 {
    guard("lq_deposit_surface", LQ_OFF, LQ_PANIC, || state::shared().deposit_surface(mesh, u0, v0, u1, v1, clear, turbid))
}

/// P1: the wetness atlas for Unity's shaders: its D3D11 view (null: none, or the liquid off), size, encoding (0 half
/// floats in micrometres, 1 8 bits with films log2-encoded), and a number that changes whenever the rectangles are packed
/// anew
///
/// # Safety
/// The pointers are null or writable.
#[no_mangle]
pub unsafe extern "C" fn lq_get_atlas(width: *mut i32, height: *mut i32, encoding: *mut i32, generation: *mut i32) -> *mut c_void {
    let null = std::ptr::null_mut();
    guard("lq_get_atlas", null, null, || {
        let p = &PUBLISHED;
        unsafe {
            for (out, v) in [(width, &p.atlas_width), (height, &p.atlas_height), (encoding, &p.atlas_encoding), (generation, &p.atlas_generation)] {
                if let Some(o) = out.as_mut() {
                    *o = v.load(Ordering::Relaxed);
                }
            }
        }
        p.atlas_srv.load(Ordering::Relaxed)
    })
}

/// The liquid of each atlas texel's films (D3D11 view, the atlas' size and generation; null: none): R8G8_UNORM, the clear
/// film's liquid type + 1 and the turbid film's (x 255), 0 none (design section 50)
#[no_mangle]
pub extern "C" fn lq_get_atlas_types() -> *mut c_void {
    let null = std::ptr::null_mut();
    guard("lq_get_atlas_types", null, null, || PUBLISHED.atlas_types_srv.load(Ordering::Relaxed))
}

/// P1: the meshes' rectangles: mesh ids, per mesh uv scale (x y) and offset (z w) in the atlas, the uv set (0 uv0, 1
/// uv1). Returns how many there are (at most capacity written); LQ_OFF / LQ_PANIC
///
/// # Safety
/// `ids` holds `capacity` ints, `st4` 4 x `capacity` floats, `uv_sets` `capacity` ints (each may be null).
#[no_mangle]
pub unsafe extern "C" fn lq_get_rects(ids: *mut i32, st4: *mut f32, uv_sets: *mut i32, capacity: i32) -> i32 {
    guard("lq_get_rects", LQ_OFF, LQ_PANIC, || {
        let shared = state::shared();
        let n = shared.rect_ids.len();
        for i in 0..n.min(capacity.max(0) as usize) {
            unsafe {
                if !ids.is_null() {
                    *ids.add(i) = shared.rect_ids[i];
                }
                if !st4.is_null() {
                    for k in 0..4 {
                        *st4.add(i * 4 + k) = shared.rect_st[i * 4 + k];
                    }
                }
                if !uv_sets.is_null() {
                    *uv_sets.add(i) = shared.rect_uv_sets[i];
                }
            }
        }
        n as i32
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A panic inside an entry: LQ_PANIC, then LQ_OFF from every call (null from the view getters); lq_destroy still runs
    #[test]
    fn a_panic_turns_the_liquid_off() {
        assert_eq!(guard("test", LQ_OFF, LQ_PANIC, || -> i32 { panic!("on purpose") }), LQ_PANIC);
        assert_eq!(lq_clear(), LQ_OFF);
        assert_eq!(lq_reset(), LQ_OFF);
        assert!(unsafe { lq_get_atlas(std::ptr::null_mut(), std::ptr::null_mut(), std::ptr::null_mut(), std::ptr::null_mut()) }.is_null());
        assert_eq!(lq_destroy(), LQ_OK); // still releases
        BROKEN.store(false, Ordering::Release);
        assert_eq!(lq_clear(), LQ_OK);
    }
}
