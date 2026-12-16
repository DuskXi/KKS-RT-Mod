//! The liquid's GPU side: its root signature, compute pipelines (native/Liquid.hlsl), buffers, query heap, the debug texture
//! and the wetness atlas; one frame's commands (Record), read back a few frames later. It depends on nothing inside the
//! bridge but what the C ABI hands over. Order in a camera frame (the bridge's rule: one direct queue, one command list,
//! no async compute): skinning -> bottom levels -> top level -> [liquid: frame start, N fixed substeps, the wetness atlas,
//! debug points, statistics] -> ray tracing. Time: the game's own clock as committed with each camera frame, fixed
//! substeps (480 Hz by default: fewer let a resting liquid sink into itself, docs/liquid: the design, end of section 5; at
//! most 16 a frame, the rest dropped), never the number of traced frames. Nothing here may take the bridge down: a failure
//! turns the liquid off and logs; the bridge goes on.

use std::collections::{HashMap, HashSet, VecDeque};
use std::ffi::c_void;
use std::mem::ManuallyDrop;

use windows::core::{Interface, PCWSTR};
use windows::Win32::Foundation::{CloseHandle, RECT};
use windows::Win32::Graphics::Direct3D::{ID3DBlob, D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST};
use windows::Win32::Graphics::Direct3D11::*;
use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;
use windows::Win32::Graphics::Dxgi::{IDXGIResource1, DXGI_SHARED_RESOURCE_READ, DXGI_SHARED_RESOURCE_WRITE};

use crate::abi::{LqFrame, LqHeapLayout, LqRecordOwner};
use crate::atlas::{MeshUse, Packer};
use crate::gpu::*;
use crate::state::{self, log, Commit, EmitterInput, LiquidType, Settings, SurfaceRequest, Wetting, MS_FINE, PUBLISHED, STAT_BUSY, STAT_FINE_ALIVE, STAT_FINE_STEPS, STAT_TURBID};

/// The liquid's own descriptors in the bridge's heap (see LqHeapLayout::liquid; 4: P1b's geometry map)
pub const HEAP_SLOTS: u32 = 9;
/// Root UAVs u0 - u17 (root parameters 8 - 25; u17 the MPM solver's buffer, section 75); the descriptor table is the
/// parameter after them
const ROOT_UAVS: u32 = 18;
const ROOT_TABLE: u32 = 8 + ROOT_UAVS;
/// per frame slot: each layer's counters and the rectangles its deposits asked for, the timestamps, then (P1b) the wet
/// tiles flowing and the drops waiting (16 bytes)
const READBACK_LAYER_BYTES: u64 = COUNTER_BYTES + REQUEST_BYTES;
const READBACK_STAMPS_AT: u64 = LAYERS as u64 * READBACK_LAYER_BYTES;
const READBACK_FILM_AT: u64 = READBACK_STAMPS_AT + STAMPS_PER_FRAME as u64 * 8;
/// (2026-11-17) then AMPM's leftovers as the bridge took them (LiquidAmpmBridge.hlsli: laid, failed, overwritten, waiting)
const READBACK_LEFT_AT: u64 = READBACK_FILM_AT + 16;
/// (2026-12-14) the films' drops queue (its count's 16 bytes, its particles), copied while the neural engine takes them
const READBACK_DROPS_AT: u64 = READBACK_LEFT_AT + 48;
const READBACK_DROPS_BYTES: u64 = 16 + FILM_MAX_SPAWNS as u64 * 64;
const READBACK_SLOT_BYTES: u64 = READBACK_DROPS_AT + READBACK_DROPS_BYTES;

/// (diagnostics, 2026-11-17) LIQUID_AMPM_MOTION_PROBE=1: every frame, how far the moving records moved since the last one
fn motion_probe_on() -> bool {
    std::env::var("LIQUID_AMPM_MOTION_PROBE").is_ok_and(|v| v == "1")
}

/// The kernels, in the order build.rs compiles them
#[derive(Clone, Copy, Debug)]
pub enum Kernel {
    FrameBegin,
    FrameStart,
    ClearCells,
    Emit,
    Predict,
    ScanBlocks,
    ScanSums,
    ScanAdd,
    Scatter,
    Lambda,
    Delta,
    Finish,
    Density,
    Forces,
    Viscosity,
    Apply,
    DebugClear,
    DebugSplat,
    DebugResolve,
    // section 54: the liquid's world as a picture
    WorldView,
    WorldSplat,
    // section 55: the liquid's own check of its solids
    SolidProbe,
    DepositClear,
    DepositWeights,
    Deposit,
    DepositApply,
    Handover,
    SurfaceDeposit,
    AtlasUpdate,
    AtlasClear,
    AtlasGutter,
    Walls,
    // P1b, the film flow
    TileWetClear,
    TileList,
    FilmArgs,
    FilmLoad,
    FilmPressure,
    FilmFaces,
    FilmLimit,
    FilmApply,
    FilmStore,
    // P1b: drops from films, and the particles they become
    FilmDropSum,
    FilmDrops,
    FilmSeams,
    Spawn,
    SpawnDone,
    // P2: the liquid's surface
    SurfaceClear,
    SurfaceSplat,
    SurfaceResolve,
    SurfaceFilter,
    SurfaceShade,
    // section 18: the attached layer's forces
    Layer,
    // section 22: its capillary pressure
    LayerCurvature,
    // section 64: the surface tension
    SurfaceTension,
    // section 75: the MPM solver (LiquidMpm.hlsli)
    MpmReset,
    MpmEpoch,
    MpmMark,
    MpmDilate,
    MpmAlloc,
    MpmLists,
    MpmSolid,
    MpmClear,
    MpmP2G,
    MpmGridVelocity,
    MpmFractionExtend,
    MpmFractionGradient,
    MpmNormals,
    MpmGridForce,
    MpmG2P,
    MpmEmit,
    MpmArgs,
    MpmFilm,
    // section 85: AMPM's solid bricks and its particles on the surface (LiquidAmpmBridge.hlsli)
    AmpmBrickClear,
    AmpmBricks,
    AmpmSplat,
    AmpmLeftovers,
    AmpmLeftoversDone,
    AmpmMotionProbe,
}
pub const KERNEL_COUNT: usize = 78;
/// XSPH's smoothing, its share a substep (Liquid.hlsl's XsphFactor, design section 66)
pub const XSPH_FACTOR: f32 = 0.01;
/// lq_debug_dump: floats per particle
pub const DUMP_FLOATS: usize = 18;

pub(crate) mod shaders {
    include!(concat!(env!("OUT_DIR"), "/shaders.rs"));
}
pub use shaders::KERNELS;

// ---- small D3D12 helpers

/// A transition barrier; borrows the resource without AddRef (the barrier lives only during ResourceBarrier)
pub(crate) fn transition(resource: &ID3D12Resource, before: D3D12_RESOURCE_STATES, after: D3D12_RESOURCE_STATES) -> D3D12_RESOURCE_BARRIER {
    D3D12_RESOURCE_BARRIER {
        Type: D3D12_RESOURCE_BARRIER_TYPE_TRANSITION,
        Flags: D3D12_RESOURCE_BARRIER_FLAG_NONE,
        Anonymous: D3D12_RESOURCE_BARRIER_0 {
            Transition: ManuallyDrop::new(D3D12_RESOURCE_TRANSITION_BARRIER {
                // SAFETY: the same pointer, not counted (ManuallyDrop: never released either)
                pResource: unsafe { std::mem::transmute_copy(resource) },
                Subresource: D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,
                StateBefore: before,
                StateAfter: after,
            }),
        },
    }
}

pub(crate) fn uav_barrier() -> D3D12_RESOURCE_BARRIER {
    D3D12_RESOURCE_BARRIER {
        Type: D3D12_RESOURCE_BARRIER_TYPE_UAV,
        Flags: D3D12_RESOURCE_BARRIER_FLAG_NONE,
        Anonymous: D3D12_RESOURCE_BARRIER_0 { UAV: ManuallyDrop::new(D3D12_RESOURCE_UAV_BARRIER { pResource: ManuallyDrop::new(None) }) },
    }
}

pub(crate) fn buffer_desc(size: u64, flags: D3D12_RESOURCE_FLAGS) -> D3D12_RESOURCE_DESC {
    D3D12_RESOURCE_DESC {
        Dimension: D3D12_RESOURCE_DIMENSION_BUFFER,
        Alignment: 0,
        Width: size.max(256),
        Height: 1,
        DepthOrArraySize: 1,
        MipLevels: 1,
        Format: DXGI_FORMAT_UNKNOWN,
        SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
        Layout: D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
        Flags: flags,
    }
}

/// One kernel with the step constants, then a UAV barrier
fn dispatch(list: &ID3D12GraphicsCommandList4, pso: &ID3D12PipelineState, step: &[u32; 8], gx: u32, gy: u32) {
    unsafe {
        list.SetPipelineState(pso);
        list.SetComputeRoot32BitConstants(1, 8, step.as_ptr().cast(), 0);
        list.Dispatch(gx.max(1), gy.max(1), 1);
        list.ResourceBarrier(&[uav_barrier()]);
    }
}

/// Copies bytes into a mapped upload buffer
fn write(up: *mut u8, at: u64, bytes: &[u8]) {
    // SAFETY: callers keep at + len within the buffer's capacity (the upload layout below)
    unsafe { std::ptr::copy_nonoverlapping(bytes.as_ptr(), up.add(at as usize), bytes.len()) };
}

// ---- the emitters' particles per substep (fractional parts carried over), their positions moved along the frame

/// An emitter's state across substeps: the fraction of a particle not yet made, the particles made so far
#[derive(Clone, Copy, Default, Debug)]
pub struct Nozzle {
    pub fraction: f64,
    pub emitted: u32,
    pub elapsed: f64, // simulated seconds it has run (its duration counts these: design section 41)
}

pub struct Emission {
    pub emitted: Vec<EmitterGpu>, // MAX_SUBSTEPS x MAX_EMITTERS
    pub total: [u32; MAX_SUBSTEPS as usize],
    pub count: [u32; MAX_SUBSTEPS as usize],
}

pub fn split_emitters(
    emitters: &[EmitterInput],
    steps: u32,
    h: f64,
    spacing: f32,
    accumulators: &mut HashMap<i32, Nozzle>,
    last: &HashMap<i32, [f32; 3]>,
) -> Emission {
    let mut out = Emission {
        emitted: vec![EmitterGpu::default(); MAX_SUBSTEPS as usize * MAX_EMITTERS],
        total: [0; MAX_SUBSTEPS as usize],
        count: [0; MAX_SUBSTEPS as usize],
    };
    let particle_volume = f64::from(spacing) * f64::from(spacing) * f64::from(spacing);
    for k in 0..(steps.min(MAX_SUBSTEPS) as usize) {
        let mut n = 0usize;
        for e in emitters {
            if n >= MAX_EMITTERS || !(e.rate > 0.0) || !e.rate.is_finite() {
                continue;
            }
            let nozzle = accumulators.entry(e.id).or_default();
            // the part of this substep inside its duration (simulated time: the volume is the rate's integral over the time
            // simulated, at any frame rate; a frame the host fell behind on covers less of it, design section 41)
            let start = nozzle.elapsed + k as f64 * h;
            let open = if e.duration > 0.0 { (f64::from(e.duration) - start).clamp(0.0, h) } else { h };
            nozzle.fraction += f64::from(e.rate) * open / particle_volume;
            let whole = nozzle.fraction.floor();
            nozzle.fraction -= whole;
            let count = whole.min(4096.0) as u32;
            if count == 0 {
                continue;
            }
            let (emitted, fraction) = (nozzle.emitted, nozzle.fraction);
            nozzle.emitted = nozzle.emitted.wrapping_add(count);
            let g = &mut out.emitted[k * MAX_EMITTERS + n];
            let t = (k + 1) as f32 / steps as f32;
            let from = last.get(&e.id).copied().unwrap_or(e.pos);
            for c in 0..3 {
                g.pos[c] = from[c] + (e.pos[c] - from[c]) * t;
                g.vel[c] = e.vel[c];
            }
            let mut dir = e.dir;
            let len = (dir[0] * dir[0] + dir[1] * dir[1] + dir[2] * dir[2]).sqrt();
            if !(len > 1e-6) {
                dir = [0.0, -1.0, 0.0];
            } else {
                dir.iter_mut().for_each(|d| *d /= len);
            }
            g.dir = dir;
            // the jet's speed and its nozzle: rate = pi R^2 v
            let rate = e.rate;
            let mut radius = 0.5 * spacing;
            let mut speed = e.speed;
            if speed > 0.01 {
                radius = (rate / (std::f32::consts::PI * speed)).sqrt().max(0.5 * spacing).min(0.1);
            }
            speed = speed.max(rate / (std::f32::consts::PI * radius * radius));
            g.speed = speed.min(40.0);
            g.radius = radius;
            g.cos_spread = (e.spread.max(0.0).min(89.0) * std::f32::consts::PI / 180.0).cos();
            g.kind = e.kind.clamp(0, MAX_TYPES as i32 - 1) as u32;
            g.first = out.total[k];
            g.count = count;
            g.seed = pcg(e.id as u32 ^ 0x9E37_79B9);
            // the jet as layers of its cross-section at the rest spacing, one each time it moves on by a layer's thickness
            // (LiquidEmit): a particle's place in its layer by its number, its distance from the nozzle by its age
            g.emitted = emitted;
            g.slots = ((std::f32::consts::PI * radius * radius) / (spacing * spacing)).round().max(1.0) as u32;
            g.interval = (particle_volume / f64::from(rate)) as f32;
            g.age = ((f64::from(count) - 1.0 + fraction) * particle_volume / f64::from(rate)) as f32;
            out.total[k] += count;
            n += 1;
        }
        out.count[k] = n as u32;
    }
    for e in emitters.iter().filter(|e| e.rate > 0.0 && e.rate.is_finite()) {
        if let Some(nozzle) = accumulators.get_mut(&e.id) {
            nozzle.elapsed += f64::from(steps.min(MAX_SUBSTEPS)) * h;
        }
    }
    out
}

/// The caps of the VRAM tier (TIER_LIMITS) over the settings
pub fn apply_tier(s: &mut Settings) {
    let limit = &TIER_LIMITS[s.tier.min(2) as usize];
    s.capacity = s.capacity.min(limit.capacity);
    s.max_substeps = s.max_substeps.min(limit.substeps);
    s.iterations = s.iterations.min(limit.iterations);
    s.viscosity_iterations = s.viscosity_iterations.min(limit.viscosity_iterations);
}

/// Fixed substeps for the game's clock: (how many now, the new simulated time)
pub fn substeps(sim_time: f64, now: f64, h: f64, most: u32) -> (u32, f64) {
    if now <= sim_time {
        return (0, sim_time);
    }
    let wanted = ((now - sim_time) / h).floor();
    let most = most.clamp(1, MAX_SUBSTEPS);
    if wanted > f64::from(most) {
        (most, now) // too far behind (a load, a stall): the rest is dropped
    } else {
        let steps = wanted as u32;
        (steps, sim_time + f64::from(steps) * h)
    }
}

// ---- the system

/// The particle buffers (made when first needed, again when the capacity changes)
struct Buffers {
    particles: ID3D12Resource,
    pred: ID3D12Resource,
    vel: ID3D12Resource,
    lambda: ID3D12Resource,
    sort_cell: ID3D12Resource,
    keys: ID3D12Resource,
    cells: ID3D12Resource,
    counters: ID3D12Resource,
    scratch: ID3D12Resource,
    walls: ID3D12Resource,
    requests: ID3D12Resource,
    elastic: ID3D12Resource, // section 62: the elastic stress, two halves and the new values
}

impl Buffers {
    fn into_all(self) -> [ID3D12Resource; 12] {
        [self.particles, self.pred, self.vel, self.lambda, self.sort_cell, self.keys, self.cells, self.counters, self.scratch, self.walls, self.requests, self.elastic]
    }
}

/// Debug points: a texture both devices share (Unity draws it), at a fraction of the depth's size
struct DebugTexture {
    _tex11: ID3D11Texture2D,
    tex12: ID3D12Resource,
    srv: ID3D11ShaderResourceView,
    depth: ID3D12Resource,
    width: u32,
    height: u32,
}

/// P1: the wetness atlas, a texture both devices share (Unity's shaders read it), the deposits' table, the tile map, the
/// records' rectangles for the ray tracing's hits
struct AtlasTexture {
    _tex11: ID3D11Texture2D,
    tex12: ID3D12Resource,
    srv: ID3D11ShaderResourceView,
    deposits: ID3D12Resource,
    tile_map: ID3D12Resource,
    wet_records: ID3D12Resource,
    /// P1b: the geometry map (R32_UINT, the atlas' size; a render target, read by the film's kernels), the flowing tiles,
    /// the film's work buffer, the indirect dispatch's arguments
    geom: ID3D12Resource,
    film_tiles: ID3D12Resource,
    film: ID3D12Resource,
    args: ID3D12Resource,
    /// the liquid of each texel's films (R8G8_UNORM, the atlas' size: the clear film's liquid + 1, the turbid film's; 0 none;
    /// design section 50); none where the GPU cannot read and write the format in a shader
    types: Option<(ID3D11Texture2D, ID3D12Resource, ID3D11ShaderResourceView)>,
}

/// P2: the liquid's surface (section 15 of the design): its work buffer (six planes of 4 bytes a texel: the front key, the
/// thickness, the front distance twice, the thickness smoothed twice) and the two textures both devices share (Unity
/// composites them)
struct SurfaceTargets {
    _a11: ID3D11Texture2D,
    a12: ID3D12Resource,
    a_srv: ID3D11ShaderResourceView,
    _b11: ID3D11Texture2D,
    b12: ID3D12Resource,
    b_srv: ID3D11ShaderResourceView,
    work: ID3D12Resource,
    width: u32,
    height: u32,
}

struct Upload {
    buffer: ID3D12Resource,
    data: *mut u8,
    capacity: u64,
}

/// LIQUID_DUMP (tests only, never in the game): per layer the counters (16 bytes), then its particles (64 bytes each) and
/// their Keys (16 bytes each: the attached layer's height, acceleration, open contact line), at the layer's capacity
struct Dump {
    _buffer: ID3D12Resource,
    data: *const u8,
    capacity: [u32; LAYERS],
    layer_bytes: u64,
}

/// One layer of particles (docs/liquid, the design, section 16): the coarse one at the scene's spacing, the fine one for
/// small amounts of thick liquid. Each is its own solve (its buffers, constants, substeps); the kernels are the same.
struct Layer {
    bufs: Option<Buffers>,
    capacity: u32,
    buffer_reset: bool, // new buffers: cleared on their first frame
    viscous: bool,      // the implicit viscosity runs (a thick liquid was emitted lately)
    current_half: u32,
    alive_seen: u32,    // as last read back
    free_seen: u32,     // its free particles with free ones round them, as last read back
    elastic_types: u32, // (section 62) the liquid types with an elastic network emitted into it since it was last empty
    quiet_frames: u32,  // frames with nothing alive and nothing coming
    accumulators: HashMap<i32, Nozzle>, // the emitters' fractional particles, the particles each made
    slot_steps: [u32; SLOTS],
    slot_ran: [bool; SLOTS], // it recorded that slot's frame (its counters were copied)
}

impl Layer {
    fn new() -> Layer {
        Layer {
            bufs: None,
            capacity: 0,
            buffer_reset: false,
            viscous: false,
            current_half: 0,
            alive_seen: 0,
            free_seen: 0,
            elastic_types: 0,
            quiet_frames: 1000,
            accumulators: HashMap::new(),
            slot_steps: [0; SLOTS],
            slot_ran: [false; SLOTS],
        }
    }
}

const LAYER_NAMES: [&str; LAYERS] = ["coarse", "fine"];

/// What binds a layer for the kernels: its constants, its emitters (the first substep's), its buffers (root UAVs u0 - u15,
/// the shared ones the same for both), its particle groups and the half its particles are in
#[derive(Clone, Copy)]
struct LayerBind {
    cbv: u64,
    emitters: u64,
    uavs: [u64; ROOT_UAVS as usize],
    groups: u32,
    team_groups: u32, // a team kernel's (section 68: TEAM threads a particle)
    half: u32,
}

fn bind_layer(list: &ID3D12GraphicsCommandList4, b: &LayerBind) {
    unsafe {
        list.SetComputeRootConstantBufferView(0, b.cbv);
        list.SetComputeRootShaderResourceView(6, b.emitters);
        for (u, va) in b.uavs.iter().enumerate() {
            list.SetComputeRootUnorderedAccessView(8 + u as u32, *va);
        }
    }
}

/// LIQUID_PROFILE (diagnostics: the host's checks, or the game with the variable set): every dispatch of the layers' substeps
/// timed on its own (a timestamp before and after), summed per layer and kernel, and logged every 120 frames in ms a frame
const PROFILE_STAMPS: u32 = 16384; // a slot's

struct Profiler {
    heap: ID3D12QueryHeap,
    readback: ID3D12Resource,
    data: *const u8,
    recorded: [std::cell::RefCell<Vec<(u8, u8)>>; SLOTS], // per slot: each timed dispatch's layer and kernel, in order
    slot: std::cell::Cell<usize>,
    sums: [[f64; KERNEL_COUNT]; LAYERS],
    frames: u32,
}

impl Profiler {
    fn new(dev12: &ID3D12Device5) -> Option<Profiler> {
        let query = D3D12_QUERY_HEAP_DESC { Type: D3D12_QUERY_HEAP_TYPE_TIMESTAMP, Count: PROFILE_STAMPS * SLOTS as u32, NodeMask: 0 };
        let mut heap: Option<ID3D12QueryHeap> = None;
        unsafe { dev12.CreateQueryHeap(&query, &mut heap) }.ok()?;
        let bytes = u64::from(PROFILE_STAMPS) * SLOTS as u64 * 8;
        let readback = System::make_buffer(dev12, bytes, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST)?;
        let all = D3D12_RANGE { Begin: 0, End: bytes as usize };
        let mut mapped: *mut c_void = std::ptr::null_mut();
        unsafe { readback.Map(0, Some(&all), Some(&mut mapped)) }.ok()?;
        log("liquid: profiling every dispatch (LIQUID_PROFILE)");
        Some(Profiler {
            heap: heap?,
            readback,
            data: mapped as *const u8,
            recorded: std::array::from_fn(|_| std::cell::RefCell::new(Vec::new())),
            slot: std::cell::Cell::new(0),
            sums: [[0.0; KERNEL_COUNT]; LAYERS],
            frames: 0,
        })
    }

    /// Before a dispatch: its first timestamp (None when the slot's are used up)
    fn begin(&self, list: &ID3D12GraphicsCommandList4, layer: usize, kernel: Kernel) -> Option<u32> {
        let slot = self.slot.get();
        let mut recorded = self.recorded[slot].borrow_mut();
        if (recorded.len() as u32 + 1) * 2 > PROFILE_STAMPS {
            return None;
        }
        let at = slot as u32 * PROFILE_STAMPS + recorded.len() as u32 * 2;
        recorded.push((layer as u8, kernel as u8));
        unsafe { list.EndQuery(&self.heap, D3D12_QUERY_TYPE_TIMESTAMP, at) };
        Some(at)
    }

    /// The frame's timestamps into the readback (at its end)
    fn resolve(&self, list: &ID3D12GraphicsCommandList4) {
        let slot = self.slot.get();
        let n = self.recorded[slot].borrow().len() as u32 * 2;
        if n > 0 {
            let first = slot as u32 * PROFILE_STAMPS;
            unsafe { list.ResolveQueryData(&self.heap, D3D12_QUERY_TYPE_TIMESTAMP, first, n, &self.readback, u64::from(first) * 8) };
        }
    }

    /// A slot's frame done (after its fence): its times summed in, the table logged every 120 frames
    fn read(&mut self, slot: usize, frequency: u64) {
        let recorded = std::mem::take(&mut *self.recorded[slot].borrow_mut());
        if recorded.is_empty() || frequency == 0 {
            return;
        }
        let first = slot * PROFILE_STAMPS as usize;
        let t = |i: usize| unsafe { std::ptr::read_unaligned(self.data.add((first + i) * 8).cast::<u64>()) };
        for (i, &(layer, kernel)) in recorded.iter().enumerate() {
            let (a, b) = (t(i * 2), t(i * 2 + 1));
            if b >= a {
                self.sums[usize::from(layer).min(LAYERS - 1)][usize::from(kernel).min(KERNEL_COUNT - 1)] += (b - a) as f64 * 1000.0 / frequency as f64;
            }
        }
        self.frames += 1;
        if self.frames % 120 == 0 {
            for (l, sums) in self.sums.iter().enumerate() {
                let mut rows: Vec<(usize, f64)> = sums.iter().copied().enumerate().filter(|&(_, ms)| ms > 0.0).collect();
                rows.sort_by(|a, b| b.1.partial_cmp(&a.1).unwrap_or(std::cmp::Ordering::Equal));
                let total: f64 = rows.iter().map(|r| r.1).sum();
                let text: Vec<String> = rows.iter().take(12).map(|&(k, ms)| format!("{} {:.3}", KERNELS[k].trim_start_matches("Liquid"), ms / f64::from(self.frames))).collect();
                log(&format!("liquid profile, {} layer, {} frames: {:.3} ms a frame: {}", LAYER_NAMES[l], self.frames, total / f64::from(self.frames), text.join(", ")));
            }
        }
    }
}

/// The volume ledger (design section 41), m3: what was emitted, where it is now, what left
#[derive(Default)]
struct Ledger {
    emitted: f64,
    particles: f64,
    film: f64,
    soaked: f64,
    residue: f64,
    evaporated: f64,
    lost: f64,
    spacing: [f32; LAYERS], // the layers' particle spacing as last emitted (what a dropped particle held)
}

impl Ledger {
    fn publish(&self) {
        let ul = |v: f64| (v * 1e9).round().clamp(0.0, 2.0e9) as i32;
        PUBLISHED.stat(state::STAT_VOL_EMITTED, ul(self.emitted));
        PUBLISHED.stat(state::STAT_VOL_PARTICLES, ul(self.particles));
        PUBLISHED.stat(state::STAT_VOL_FILM, ul(self.film));
        PUBLISHED.stat(state::STAT_VOL_SOAKED, ul(self.soaked));
        PUBLISHED.stat(state::STAT_VOL_RESIDUE, ul(self.residue));
        PUBLISHED.stat(state::STAT_VOL_EVAPORATED, ul(self.evaporated));
        PUBLISHED.stat(state::STAT_VOL_LOST, ul(self.lost));
    }

    /// The atlas cleared or released: its films are gone
    fn atlas_gone(&mut self) {
        self.lost += self.film + self.soaked + self.residue;
        self.film = 0.0;
        self.soaked = 0.0;
        self.residue = 0.0;
    }
}

pub struct System {
    profile: Option<Profiler>,
    dev12: ID3D12Device5,
    dev11: Option<ID3D11Device5>,
    heap: ID3D12DescriptorHeap,
    descriptor_size: u32,
    layout: LqHeapLayout,
    root: ID3D12RootSignature,
    // (design section 84) both empty until the first frame with liquid work takes them from their thread (`pipelines`)
    pso: Vec<ID3D12PipelineState>,
    // P1b: the geometry map's rasterization (its own render target view heap) and the film's indirect dispatches
    geom_pso: Option<ID3D12PipelineState>,
    pipelines: Option<PipelineBuild>,
    rtv_heap: ID3D12DescriptorHeap,
    dispatch: ID3D12CommandSignature,
    rastered: HashMap<i32, (u32, u32, u32)>, // mesh -> (slot, triangles, uv set) drawn into the geometry map
    timestamps: ID3D12QueryHeap,
    readback: ID3D12Resource,
    readback_data: *const u8,
    frequency: u64,
    layers: [Layer; LAYERS],
    upload: [Option<Upload>; SLOTS],
    debug: Option<DebugTexture>,
    debug_failed: bool,
    debug_shown: bool,
    atlas: Option<AtlasTexture>,
    atlas_failed: bool,
    surface: Option<SurfaceTargets>,
    surface_quiet: u32, // frames with no particles (as read back) and nothing emitted: past ~2 s the surface's targets go
    surface_failed: bool,
    atlas_readable: bool,
    atlas_clock: f64,
    atlas_cadence: u64, // (lq_reset) the record the films' update cadence (every 4th) counts from, as a new process' first
    packer: Packer,
    requested: HashSet<i32>,
    areas: HashMap<i32, (usize, f32)>, // mesh -> (its triangles' address, area)
    slot_atlas: [bool; SLOTS],
    slot_left: [bool; SLOTS], // (2026-11-17) AMPM's leftovers taken in that frame (their counts read back)
    /// (diagnostics, 2026-11-17) bricks built in that frame (their fastest surface read back), its frame step and game time
    slot_bricks: [(bool, f64, f64); SLOTS],
    slot_drops: [bool; SLOTS], // the films' drops queue copied in that frame (the neural engine's)
    zero: Option<ID3D12Resource>, // 16 bytes of zeros (a committed buffer is made zeroed): the drops queue's count set back
    /// AMPM's leftovers as the bridge took them, last read back: laid (1e-12 m3), failed (1e-12 m3), overwritten, waiting
    ampm_left: [u32; 4],
    slot_meshes: [Vec<i32>; SLOTS], // each frame slot's records' meshes (the fastest surface's record -> its mesh)
    /// (design section 54) a picture of the liquid's world on its way back: the frame slot it was drawn in, its buffers, its
    /// size, the records it showed (mesh, flags, kind, slot, room, triangles, material, record)
    world: Option<(usize, ID3D12Resource, ID3D12Resource, u32, u32, Vec<[i32; 8]>)>,
    slot_atlas_update: [bool; SLOTS], // its films' update ran (the ledger's film, soaked, residue counters are then filled)
    pass_through: bool, // a record the liquid passes through (a hidden character's) was in the last frame's tables
    ledger: Ledger,
    owned: HashMap<usize, (i64, i32)>, // bytes and ledger category of each live resource
    memory: [i64; 2],                  // video, system bytes
    retired: VecDeque<(u64, ID3D12Resource)>,
    retired_views: VecDeque<(u64, ID3D11ShaderResourceView)>,
    records: u64,
    failed: bool,
    // (section 85) AMPM, the adaptive MPM, for the MPM liquids when the setting asks: its worker on a compute queue of its
    // own; the bridge's queue (its fence, the waits on AMPM's snapshots)
    queue: Option<ID3D12CommandQueue>,
    ampm_rt: Option<crate::ampm_rt::AmpmRuntime>,
    ampm_failed: bool,
    ampm_frames: u64,
    ampm_quiet: u32, // frames since the MPM liquids last poured (the log's rate)
    slot_has_data: [bool; SLOTS],
    slot_debug: [bool; SLOTS],
    /// LIQUID_DUMP (tests): each frame's particles and their layer data copied back (lq_debug_dump)
    dump: Option<Dump>,
    dump_on: bool,
    wet_tiles: u32, // the atlas' wet tiles (and their neighbours) as last read back: films that still change
    drops_waiting: u32, // drops the films made, not yet particles (as last read back): the particles must run
    sim_time: f64,
    sim_elapsed: f64, // simulated seconds so far (STAT_SIM_TICKS)
    last_time: f64,
    sim_time_known: bool,
    last_time_known: bool,
    last_emitter_pos: HashMap<i32, [f32; 3]>,
    ampm_reset: bool, // (lq_reset) for the AMPM worker, with the next inputs it is handed
    turbid_type: Option<usize>, // the turbid liquid emitted last: what the turbid film's drops become
    mpm: crate::mpm::Mpm,       // section 75: the MPM solver's liquids
}

fn fail_log(what: &str) {
    log(&format!("liquid: {what} failed: the liquid is off (the bridge goes on)"));
}

/// The device lost while making `what` (logged): the liquid stays off
fn device_lost(dev12: &ID3D12Device5, what: &str) -> bool {
    match unsafe { dev12.GetDeviceRemovedReason() } {
        Ok(()) => false,
        Err(e) => {
            log(&format!("liquid: the device was lost while making {what}: {e}; the liquid is off (the bridge goes on)"));
            true
        }
    }
}

/// (design section 84) the liquid's pipelines: its compute kernels' and the geometry map's rasterization
struct Pipelines {
    compute: Vec<ID3D12PipelineState>,
    geom: ID3D12PipelineState,
}

/// D3D12's device, root signatures and pipeline states are free-threaded: made on one thread, used on another
struct Sendable<T>(T);
// SAFETY: only D3D12 objects (free-threaded, their reference counts atomic) and std's thread-safe types go in
unsafe impl<T> Send for Sendable<T> {}

impl<T> Sendable<T> {
    /// the whole value (a closure that called this captured all of it, not its fields one by one)
    fn into_inner(self) -> T {
        self.0
    }
}

/// The pipelines being made on their thread (started by System::create)
struct PipelineBuild {
    handle: std::thread::JoinHandle<Sendable<Result<(Pipelines, f64), String>>>,
    cancel: std::sync::Arc<std::sync::atomic::AtomicBool>,
}

/// The pipelines (the thread's work; the reason as text when one cannot be made, or `cancel` was set: the system went)
fn build_pipelines(dev12: &ID3D12Device5, root: &ID3D12RootSignature, cancel: &std::sync::atomic::AtomicBool) -> Result<Pipelines, String> {
    use std::sync::atomic::Ordering::Relaxed;
    let mut compute = Vec::with_capacity(KERNEL_COUNT);
    for (k, blob) in shaders::BLOBS.iter().enumerate() {
        if cancel.load(Relaxed) {
            return Err("the pipelines were not finished (the liquid went first)".into());
        }
        let desc = D3D12_COMPUTE_PIPELINE_STATE_DESC {
            // SAFETY: borrowed for the call (ManuallyDrop: not released)
            pRootSignature: unsafe { std::mem::transmute_copy(root) },
            CS: D3D12_SHADER_BYTECODE { pShaderBytecode: blob.as_ptr().cast(), BytecodeLength: blob.len() },
            ..Default::default()
        };
        match unsafe { dev12.CreateComputePipelineState::<ID3D12PipelineState>(&desc) } {
            Ok(p) => compute.push(p),
            Err(e) => return Err(format!("compute pipeline {k} ({}) could not be created: {e}", KERNELS[k])),
        }
    }
    // P1b: the geometry map's rasterization: the same root signature (the vertex shader reads the meshes through the
    // table), no input layout, no depth, one R32_UINT target
    let mut blend = D3D12_BLEND_DESC::default();
    blend.RenderTarget[0].RenderTargetWriteMask = D3D12_COLOR_WRITE_ENABLE_ALL.0 as u8;
    let mut formats = [DXGI_FORMAT_UNKNOWN; 8];
    formats[0] = DXGI_FORMAT_R32_UINT;
    let raster = D3D12_GRAPHICS_PIPELINE_STATE_DESC {
        // SAFETY: borrowed for the call
        pRootSignature: unsafe { std::mem::transmute_copy(root) },
        VS: D3D12_SHADER_BYTECODE { pShaderBytecode: shaders::GEOM_VS.as_ptr().cast(), BytecodeLength: shaders::GEOM_VS.len() },
        PS: D3D12_SHADER_BYTECODE { pShaderBytecode: shaders::GEOM_PS.as_ptr().cast(), BytecodeLength: shaders::GEOM_PS.len() },
        BlendState: blend,
        SampleMask: u32::MAX,
        RasterizerState: D3D12_RASTERIZER_DESC {
            FillMode: D3D12_FILL_MODE_SOLID,
            CullMode: D3D12_CULL_MODE_NONE,
            DepthClipEnable: true.into(),
            ..Default::default()
        },
        PrimitiveTopologyType: D3D12_PRIMITIVE_TOPOLOGY_TYPE_TRIANGLE,
        NumRenderTargets: 1,
        RTVFormats: formats,
        SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
        ..Default::default()
    };
    let geom = unsafe { dev12.CreateGraphicsPipelineState::<ID3D12PipelineState>(&raster) }
        .map_err(|e| format!("the geometry map's pipeline could not be created: {e}"))?;
    Ok(Pipelines { compute, geom })
}

impl System {
    /// None (logged) when something cannot be made: the liquid stays off
    pub fn create(
        dev12: ID3D12Device5,
        dev11: Option<ID3D11Device5>,
        queue: Option<&ID3D12CommandQueue>,
        heap: ID3D12DescriptorHeap,
        descriptor_size: u32,
        layout: LqHeapLayout,
    ) -> Option<System> {
        if device_lost(&dev12, "nothing yet (it was lost before)") {
            return None;
        }
        let started = std::time::Instant::now();
        let root = Self::create_root_signature(&dev12, &layout)?;
        // (design section 84) the pipelines on a thread of their own: the first frame with liquid work takes them
        let (mut pso, mut geom_pso, mut pipelines) = (Vec::new(), None, None);
        let cancel = std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false));
        let job = Sendable((dev12.clone(), root.clone(), cancel.clone()));
        let spawned = std::thread::Builder::new().name("kks_liquid pipelines".into()).spawn(move || {
            let (dev12, root, cancel) = job.into_inner();
            let started = std::time::Instant::now();
            let made = build_pipelines(&dev12, &root, &cancel);
            Sendable(made.map(|p| (p, started.elapsed().as_secs_f64() * 1000.0)))
        });
        match spawned {
            Ok(handle) => pipelines = Some(PipelineBuild { handle, cancel }),
            Err(e) => {
                // no thread: made here, as before section 84
                log(&format!("liquid: no thread for the pipelines ({e}): they are made now"));
                match build_pipelines(&dev12, &root, &cancel) {
                    Ok(p) => {
                        pso = p.compute;
                        geom_pso = Some(p.geom);
                    }
                    Err(e) => {
                        log(&format!("liquid: {e}"));
                        fail_log("pipelines");
                        return None;
                    }
                }
                if device_lost(&dev12, "the pipelines") {
                    return None;
                }
            }
        }
        let rtv_desc = D3D12_DESCRIPTOR_HEAP_DESC { Type: D3D12_DESCRIPTOR_HEAP_TYPE_RTV, NumDescriptors: 1, Flags: D3D12_DESCRIPTOR_HEAP_FLAG_NONE, NodeMask: 0 };
        let Ok(rtv_heap) = (unsafe { dev12.CreateDescriptorHeap::<ID3D12DescriptorHeap>(&rtv_desc) }) else {
            fail_log("render target view heap");
            return None;
        };
        let argument = D3D12_INDIRECT_ARGUMENT_DESC { Type: D3D12_INDIRECT_ARGUMENT_TYPE_DISPATCH, ..Default::default() };
        let signature = D3D12_COMMAND_SIGNATURE_DESC { ByteStride: 12, NumArgumentDescs: 1, pArgumentDescs: &argument, NodeMask: 0 };
        let mut dispatch: Option<ID3D12CommandSignature> = None;
        if unsafe { dev12.CreateCommandSignature(&signature, None::<&ID3D12RootSignature>, &mut dispatch) }.is_err() || dispatch.is_none() {
            fail_log("indirect dispatch signature");
            return None;
        }
        let query = D3D12_QUERY_HEAP_DESC { Type: D3D12_QUERY_HEAP_TYPE_TIMESTAMP, Count: STAMPS_PER_FRAME * SLOTS as u32, NodeMask: 0 };
        let mut timestamps: Option<ID3D12QueryHeap> = None;
        if unsafe { dev12.CreateQueryHeap(&query, &mut timestamps) }.is_err() || timestamps.is_none() {
            fail_log("timestamp query heap");
            return None;
        }
        if device_lost(&dev12, "the indirect signature and the query heap") {
            return None;
        }
        let readback_bytes = SLOTS as u64 * READBACK_SLOT_BYTES;
        let readback = match Self::make_buffer(&dev12, readback_bytes, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST) {
            Some(r) => r,
            None => {
                fail_log("readback buffer");
                return None;
            }
        };
        let all = D3D12_RANGE { Begin: 0, End: readback_bytes as usize };
        let mut mapped: *mut c_void = std::ptr::null_mut();
        let result = unsafe { readback.Map(0, Some(&all), Some(&mut mapped)) };
        if result.is_err() || mapped.is_null() {
            let removed = unsafe { dev12.GetDeviceRemovedReason() };
            log(&format!("liquid: the readback buffer could not be mapped: {result:?} (the device: {removed:?})"));
            fail_log("readback map");
            return None;
        }
        let frequency = queue.and_then(|q| unsafe { q.GetTimestampFrequency() }.ok()).unwrap_or(0);
        let profile = if std::env::var_os("LIQUID_PROFILE").is_some() { Profiler::new(&dev12) } else { None };
        let mut system = System {
            profile,
            dev12,
            dev11,
            heap,
            descriptor_size,
            layout,
            root,
            pso,
            geom_pso,
            pipelines,
            rtv_heap,
            dispatch: dispatch.unwrap(),
            rastered: HashMap::new(),
            timestamps: timestamps.unwrap(),
            readback: readback.clone(),
            readback_data: mapped as *const u8,
            frequency,
            layers: [Layer::new(), Layer::new()],
            upload: [None, None, None],
            debug: None,
            debug_failed: false,
            debug_shown: false,
            atlas: None,
            atlas_failed: false,
            surface: None,
            surface_quiet: 0,
            surface_failed: false,
            atlas_readable: false,
            atlas_clock: 0.0,
            atlas_cadence: 0,
            packer: Packer::default(),
            requested: HashSet::new(),
            areas: HashMap::new(),
            slot_atlas: [false; SLOTS],
            slot_left: [false; SLOTS],
            slot_bricks: [(false, 0.0, 0.0); SLOTS],
            slot_drops: [false; SLOTS],
            zero: None,
            ampm_left: [0; 4],
            slot_meshes: std::array::from_fn(|_| Vec::new()),
            world: None,
            slot_atlas_update: [false; SLOTS],
            pass_through: false,
            ledger: Ledger::default(),
            owned: HashMap::new(),
            memory: [0; 2],
            retired: VecDeque::new(),
            retired_views: VecDeque::new(),
            records: 0,
            failed: false,
            queue: queue.cloned(),
            ampm_rt: None,
            ampm_failed: false,
            ampm_frames: 0,
            ampm_quiet: u32::MAX,
            slot_has_data: [false; SLOTS],
            slot_debug: [false; SLOTS],
            dump: None,
            dump_on: std::env::var_os("LIQUID_DUMP").is_some(),
            wet_tiles: 0,
            drops_waiting: 0,
            sim_time: 0.0,
            sim_elapsed: 0.0,
            last_time: 0.0,
            sim_time_known: false,
            last_time_known: false,
            last_emitter_pos: HashMap::new(),
            ampm_reset: false,
            turbid_type: None,
            mpm: crate::mpm::Mpm::new(),
        };
        system.own(&readback, LEDGER_SYSTEM);
        // null views in the debug texture's, the atlas' and the surface's slots until there are any
        system.write_debug_uav(None);
        system.write_surface_views(None);
        system.write_atlas_views(None, DXGI_FORMAT_R8G8B8A8_UNORM);
        system.write_wet_records_view(None);
        system.write_geom_view(None);
        system.write_types_view(None);
        log(&format!(
            "liquid: ready in {:.0} ms ({KERNEL_COUNT} kernels{}, root signature of its own, heap slots {} - {}; Rust host)",
            started.elapsed().as_secs_f64() * 1000.0,
            if system.pipelines.is_some() { ", their pipelines being made on a thread of their own" } else { "" },
            layout.liquid,
            layout.liquid + HEAP_SLOTS - 1
        ));
        Some(system)
    }

    /// (section 85) AMPM's statistics, when it runs
    pub fn ampm_stats(&self) -> Option<crate::ampm_rt::Stats> {
        self.ampm_rt.as_ref().map(|r| r.stats())
    }

    /// (design section 84) the pipelines in place: the first frame with liquid work takes them from their thread, waiting
    /// for it if it is not done yet (what is emitted meanwhile is not lost). False: not made (logged; the liquid goes off)
    fn pipelines_ready(&mut self) -> bool {
        if self.geom_pso.is_some() {
            return true;
        }
        let Some(build) = self.pipelines.take() else {
            self.failed = true; // made neither here nor there (cannot happen: create made them or started the thread)
            return false;
        };
        let wait = std::time::Instant::now();
        let finished = build.handle.is_finished();
        let made = build.handle.join();
        let waited = if finished { 0.0 } else { wait.elapsed().as_secs_f64() * 1000.0 };
        match made {
            Ok(Sendable(Ok((p, ms)))) => {
                if device_lost(&self.dev12, "the pipelines") {
                    self.failed = true;
                    return false;
                }
                self.pso = p.compute;
                self.geom_pso = Some(p.geom);
                let waited = if waited > 0.0 { format!("; the first liquid frame waited {waited:.0} ms for them") } else { String::new() };
                log(&format!("liquid: its {KERNEL_COUNT} compute pipelines and the geometry map's made on their thread in {ms:.0} ms{waited}"));
                true
            }
            Ok(Sendable(Err(e))) => {
                log(&format!("liquid: {e}"));
                fail_log("pipelines");
                self.failed = true;
                false
            }
            Err(_) => {
                log("liquid: the pipelines' thread stopped on an internal error");
                fail_log("pipelines");
                self.failed = true;
                false
            }
        }
    }

    fn create_root_signature(dev12: &ID3D12Device5, layout: &LqHeapLayout) -> Option<ID3D12RootSignature> {
        // the bridge's heap: the meshes' index / UV / uv1 / position / last-position views (same spaces as RtShaders.hlsl),
        // the depth copy (t0 space13) and the liquid's own slots (u0 space13 the debug texture, u1 space13 the wetness atlas)
        let range = |kind, count, register, space, offset| D3D12_DESCRIPTOR_RANGE {
            RangeType: kind,
            NumDescriptors: count,
            BaseShaderRegister: register,
            RegisterSpace: space,
            OffsetInDescriptorsFromTableStart: offset,
        };
        let srv = D3D12_DESCRIPTOR_RANGE_TYPE_SRV;
        let uav = D3D12_DESCRIPTOR_RANGE_TYPE_UAV;
        let ranges = [
            range(srv, 4096, 0, 2, layout.mesh_indices),
            range(srv, 4096, 0, 3, layout.mesh_uvs),
            range(srv, 4096, 0, 6, layout.mesh_uv1s),
            range(srv, 4096, 0, 7, layout.mesh_positions),
            range(srv, 4096, 0, 10, layout.mesh_prev_positions),
            range(srv, 1, 0, 13, layout.depth),
            range(uav, 1, 0, 13, layout.liquid),
            range(uav, 1, 1, 13, layout.liquid + 1),
            range(srv, 1, 1, 13, layout.liquid + 4), // P1b: the geometry map
            range(uav, 1, 2, 13, layout.liquid + 5), // P2: the surface's work buffer and its two textures
            range(uav, 1, 3, 13, layout.liquid + 6),
            range(uav, 1, 4, 13, layout.liquid + 7),
            range(uav, 1, 5, 13, layout.liquid + 8), // the atlas' liquid types
        ];
        // [0] b0 frame constants, [1] b1 step constants, [2] - [7] t0 - t5 (TLAS, records, record info, mesh table, emitters,
        // rectangles), [8] - [25] u0 - u17, [26] the table; all space12 but the table's. 2 + 8 + 12 + 36 + 1 = 59 DWORDs of 64
        let descriptor = |kind, register| D3D12_ROOT_PARAMETER {
            ParameterType: kind,
            Anonymous: D3D12_ROOT_PARAMETER_0 { Descriptor: D3D12_ROOT_DESCRIPTOR { ShaderRegister: register, RegisterSpace: 12 } },
            ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
        };
        let mut parameters = Vec::with_capacity(25);
        parameters.push(descriptor(D3D12_ROOT_PARAMETER_TYPE_CBV, 0));
        parameters.push(D3D12_ROOT_PARAMETER {
            ParameterType: D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS,
            Anonymous: D3D12_ROOT_PARAMETER_0 { Constants: D3D12_ROOT_CONSTANTS { ShaderRegister: 1, RegisterSpace: 12, Num32BitValues: 8 } },
            ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
        });
        for i in 0..6 {
            parameters.push(descriptor(D3D12_ROOT_PARAMETER_TYPE_SRV, i));
        }
        for i in 0..ROOT_UAVS {
            parameters.push(descriptor(D3D12_ROOT_PARAMETER_TYPE_UAV, i));
        }
        parameters.push(D3D12_ROOT_PARAMETER {
            ParameterType: D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE,
            Anonymous: D3D12_ROOT_PARAMETER_0 {
                DescriptorTable: D3D12_ROOT_DESCRIPTOR_TABLE { NumDescriptorRanges: ranges.len() as u32, pDescriptorRanges: ranges.as_ptr() },
            },
            ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
        });
        let desc = D3D12_ROOT_SIGNATURE_DESC {
            NumParameters: parameters.len() as u32,
            pParameters: parameters.as_ptr(),
            NumStaticSamplers: 0,
            pStaticSamplers: std::ptr::null(),
            Flags: D3D12_ROOT_SIGNATURE_FLAG_NONE,
        };
        let mut blob: Option<ID3DBlob> = None;
        let mut error: Option<ID3DBlob> = None;
        let serialized = unsafe { D3D12SerializeRootSignature(&desc, D3D_ROOT_SIGNATURE_VERSION_1, &mut blob, Some(&mut error)) };
        let Some(blob) = blob.filter(|_| serialized.is_ok()) else {
            let why = error.map(|e| unsafe {
                let bytes = std::slice::from_raw_parts(e.GetBufferPointer() as *const u8, e.GetBufferSize());
                String::from_utf8_lossy(bytes).trim_end_matches('\0').to_string()
            });
            log(&format!("liquid: root signature: {}", why.unwrap_or_else(|| "?".into())));
            fail_log("root signature");
            return None;
        };
        // SAFETY: the blob's own bytes
        let bytes = unsafe { std::slice::from_raw_parts(blob.GetBufferPointer() as *const u8, blob.GetBufferSize()) };
        match unsafe { dev12.CreateRootSignature::<ID3D12RootSignature>(0, bytes) } {
            Ok(r) => Some(r),
            Err(_) => {
                fail_log("root signature");
                None
            }
        }
    }

    fn make_buffer(
        dev12: &ID3D12Device5,
        size: u64,
        kind: D3D12_HEAP_TYPE,
        flags: D3D12_RESOURCE_FLAGS,
        state: D3D12_RESOURCE_STATES,
    ) -> Option<ID3D12Resource> {
        let heap = D3D12_HEAP_PROPERTIES { Type: kind, ..Default::default() };
        let desc = buffer_desc(size, flags);
        let mut out: Option<ID3D12Resource> = None;
        unsafe { dev12.CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, state, None, &mut out) }.ok()?;
        out
    }

    /// LIQUID_DUMP: the layers' particles and Keys copied into a mapped readback buffer (read after the frame's fence)
    fn record_dump(&mut self, list: &ID3D12GraphicsCommandList4, run: &[bool; LAYERS], ends: &[Option<LayerBind>; LAYERS]) {
        // (section 75) the MPM solver's particles, into a readback of their own
        if self.mpm.buffer.is_some() {
            if self.mpm.dump.is_none() {
                if let Some(buffer) = Self::make_buffer(&self.dev12, crate::mpm::dump_bytes(), D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST) {
                    let mut mapped: *mut c_void = std::ptr::null_mut();
                    if unsafe { buffer.Map(0, None, Some(&mut mapped)) }.is_ok() && !mapped.is_null() {
                        self.mpm.dump = Some((buffer, mapped as *const u8));
                    }
                }
            }
            self.mpm.record_dump(list);
        }
        let capacity = [self.layers[0].capacity, self.layers[1].capacity];
        let layer_bytes = 16 + u64::from(capacity[0].max(capacity[1])) * 80;
        if self.dump.as_ref().is_none_or(|d| d.layer_bytes < layer_bytes) {
            self.dump = None;
            let Some(buffer) = Self::make_buffer(&self.dev12, layer_bytes * LAYERS as u64, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST) else {
                return;
            };
            let mut mapped: *mut c_void = std::ptr::null_mut();
            if unsafe { buffer.Map(0, None, Some(&mut mapped)) }.is_err() {
                return;
            }
            self.dump = Some(Dump { _buffer: buffer, data: mapped as *const u8, capacity, layer_bytes });
        }
        let Some(dump) = self.dump.as_mut() else {
            return;
        };
        dump.capacity = capacity;
        for l in 0..LAYERS {
            let (Some(b), Some(end)) = (self.layers[l].bufs.as_ref().filter(|_| run[l]), ends[l].as_ref()) else {
                continue;
            };
            let at = l as u64 * dump.layer_bytes;
            let n = u64::from(capacity[l]);
            unsafe {
                list.ResourceBarrier(&[
                    transition(&b.counters, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE),
                    transition(&b.particles, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE),
                    transition(&b.keys, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE),
                ]);
                list.CopyBufferRegion(&dump._buffer, at, &b.counters, 0, 16);
                list.CopyBufferRegion(&dump._buffer, at + 16, &b.particles, u64::from(end.half) * n * 64, n * 64);
                list.CopyBufferRegion(&dump._buffer, at + 16 + n * 64, &b.keys, 0, n * 16);
                list.ResourceBarrier(&[
                    transition(&b.counters, D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS),
                    transition(&b.particles, D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS),
                    transition(&b.keys, D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS),
                ]);
            }
        }
    }

    /// LIQUID_DUMP: a layer's living particles from the last frame copied (after its fence), DUMP_FLOATS each: position,
    /// state, mass, the attached layer's height H (m), open contact line directions (0 - 16), the layer acceleration, the
    /// velocity, its Info's low 16 bits, the mesh it touched, its contact's normal (a free particle: what it last touched, or
    /// none). How many were written
    pub fn dump(&self, layer: usize, out: &mut [f32]) -> usize {
        if layer == LAYERS {
            return self.mpm.dump(out); // (section 75) the MPM solver's particles
        }
        let Some(d) = self.dump.as_ref().filter(|_| layer < LAYERS) else {
            return 0;
        };
        let read = |at: u64| -> u32 { unsafe { std::ptr::read_unaligned(d.data.add(at as usize).cast::<u32>()) } };
        // IEEE half to float (the shader's f32tof16)
        let half = |bits: u32| -> f32 {
            let (sign, exp, frac) = ((bits >> 15) & 1, (bits >> 10) & 31, bits & 1023);
            let v = if exp == 0 {
                frac as f32 * 2f32.powi(-24)
            } else if exp == 31 {
                if frac == 0 { f32::INFINITY } else { f32::NAN }
            } else {
                (1.0 + frac as f32 / 1024.0) * 2f32.powi(exp as i32 - 15)
            };
            if sign == 1 { -v } else { v }
        };
        let base = layer as u64 * d.layer_bytes;
        let n = u64::from(d.capacity[layer]);
        let alive = u64::from(read(base)).min(n);
        let mut written = 0;
        for i in 0..alive {
            if (written + 1) * DUMP_FLOATS > out.len() {
                break;
            }
            let p = base + 16 + i * 64;
            let k = base + 16 + n * 64 + i * 16;
            let info = read(p + 12);
            let f = |at: u64| f32::from_bits(read(at));
            let (ky, kz) = (read(k + 4), read(k + 8));
            // the contact's normal (octahedral, 2 x 16 bits: Liquid.hlsl UnpackNormal)
            let packed = read(p + 60);
            let e = [f32::from((packed & 0xFFFF) as u16) / 65535.0 * 2.0 - 1.0, f32::from((packed >> 16) as u16) / 65535.0 * 2.0 - 1.0];
            let mut normal = [e[0], e[1], 1.0 - e[0].abs() - e[1].abs()];
            let t = (-normal[2]).clamp(0.0, 1.0);
            normal[0] += if normal[0] >= 0.0 { -t } else { t };
            normal[1] += if normal[1] >= 0.0 { -t } else { t };
            let len = (normal[0] * normal[0] + normal[1] * normal[1] + normal[2] * normal[2]).sqrt().max(1e-12);
            let normal = [normal[0] / len, normal[1] / len, normal[2] / len];
            let values = [
                f(p),
                f(p + 4),
                f(p + 8),
                ((info >> 4) & 3) as f32,
                f(p + 44),
                f(k),
                (kz >> 16).count_ones() as f32,
                half(ky & 0xFFFF),
                half(ky >> 16),
                half(kz & 0xFFFF),
                f(p + 16),
                f(p + 20),
                f(p + 24),
                (info & 0xFFFF) as f32,
                read(p + 48) as f32, // the mesh it touched
                normal[0],
                normal[1],
                normal[2],
            ];
            out[written * DUMP_FLOATS..(written + 1) * DUMP_FLOATS].copy_from_slice(&values);
            written += 1;
        }
        written
    }

    fn fail(&mut self, what: &str) -> bool {
        fail_log(what);
        self.failed = true;
        false
    }

    /// A buffer counted in the ledger (video memory for the default heap, system memory otherwise)
    fn buffer(&mut self, size: u64, kind: D3D12_HEAP_TYPE, flags: D3D12_RESOURCE_FLAGS, state: D3D12_RESOURCE_STATES) -> Option<ID3D12Resource> {
        let r = Self::make_buffer(&self.dev12, size, kind, flags, state)?;
        self.own(&r, if kind == D3D12_HEAP_TYPE_DEFAULT { LEDGER_LIQUID } else { LEDGER_SYSTEM });
        Some(r)
    }

    fn uav_buffer(&mut self, size: u64) -> Option<ID3D12Resource> {
        self.buffer(size, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS)
    }

    // ---- the memory ledger: every resource the liquid makes is counted (RTB_TrackMemory) until it is really released

    fn own(&mut self, resource: &ID3D12Resource, category: i32) {
        let desc = unsafe { resource.GetDesc() };
        let bytes = unsafe { self.dev12.GetResourceAllocationInfo(0, &[desc]) }.SizeInBytes as i64;
        self.owned.insert(resource.as_raw() as usize, (bytes, category));
        state::track_memory(category, bytes);
        self.memory[usize::from(category == LEDGER_SYSTEM)] += bytes;
        self.publish_memory();
    }

    fn disown(&mut self, resource: &ID3D12Resource) {
        if let Some((bytes, category)) = self.owned.remove(&(resource.as_raw() as usize)) {
            state::track_memory(category, -bytes);
            self.memory[usize::from(category == LEDGER_SYSTEM)] -= bytes;
            self.publish_memory();
        }
    }

    fn publish_memory(&self) {
        PUBLISHED.stat(counter::COUNT + 4, (self.memory[0] / 1024).min(0x7FFF_FFFF) as i32);
        PUBLISHED.stat(counter::COUNT + 5, (self.memory[1] / 1024).min(0x7FFF_FFFF) as i32);
    }

    /// A resource never handed to the GPU (made in a step that then failed): released at once
    fn drop_now(&mut self, resource: Option<ID3D12Resource>) {
        if let Some(r) = resource {
            self.disown(&r);
        }
    }

    /// Released once the frames that may use it are done: Record runs once per bridge frame, and the bridge waits for the
    /// fence of the frame FrameSlots back before reusing that slot
    fn retire(&mut self, resource: Option<ID3D12Resource>) {
        if let Some(r) = resource {
            self.retired.push_back((self.records, r));
        }
    }

    fn release_retired(&mut self) {
        while self.retired.front().is_some_and(|(at, _)| at + SLOTS as u64 + 1 <= self.records) {
            let (_, r) = self.retired.pop_front().unwrap();
            self.disown(&r);
        }
        // a D3D11 view Unity was handed (it holds its texture): Unity stopped using it the frame it was replaced
        while self.retired_views.front().is_some_and(|(at, _)| at + 120 <= self.records) {
            self.retired_views.pop_front();
        }
    }

    /// A layer's particle buffers go (once the GPU is done with them); it starts empty when made again
    fn retire_layer(&mut self, l: usize) {
        if let Some(b) = self.layers[l].bufs.take() {
            for r in b.into_all() {
                self.retire(Some(r));
            }
        }
        let layer = &mut self.layers[l];
        layer.capacity = 0;
        layer.alive_seen = 0;
        layer.current_half = 0;
        layer.viscous = false;
        layer.accumulators.clear();
        layer.slot_ran = [false; SLOTS];
    }

    /// (section 75) the MPM solver's buffer and counters' readback go; it starts empty when made again
    fn release_mpm(&mut self) {
        let buffer = self.mpm.buffer.take();
        self.retire(buffer);
        let args = self.mpm.args.take();
        self.retire(args);
        if let Some((r, _)) = self.mpm.readback.take() {
            self.retire(Some(r));
        }
        let dump = self.mpm.dump.take();
        self.mpm = crate::mpm::Mpm::new();
        self.mpm.dump = dump;
    }

    /// its buffer and readback made when first needed (false: they could not be)
    fn ensure_mpm(&mut self) -> bool {
        if self.mpm.buffer.is_none() {
            let Some(b) = self.uav_buffer(crate::mpm::buffer_bytes()) else {
                return false;
            };
            self.mpm.buffer = Some(b);
            self.mpm.clear();
            self.mpm.args = None;
            log(&format!("liquid: MPM solver's buffer made ({:.1} MB)", crate::mpm::buffer_bytes() as f64 / 1048576.0));
        }
        if self.mpm.args.is_none() {
            let Some(a) = self.buffer(256, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COMMON) else {
                return false;
            };
            self.mpm.args = Some(a);
        }
        if self.mpm.readback.is_none() {
            let Some(r) = self.buffer(crate::mpm::MPM_READBACK_SLOT * SLOTS as u64, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST) else {
                return false;
            };
            let mut mapped: *mut c_void = std::ptr::null_mut();
            if unsafe { r.Map(0, None, Some(&mut mapped)) }.is_err() || mapped.is_null() {
                self.retire(Some(r));
                return false;
            }
            self.mpm.readback = Some((r, mapped as *const u8));
        }
        if self.mpm.stamps.is_none() {
            let query = D3D12_QUERY_HEAP_DESC { Type: D3D12_QUERY_HEAP_TYPE_TIMESTAMP, Count: 2 * SLOTS as u32, NodeMask: 0 };
            let mut heap: Option<ID3D12QueryHeap> = None;
            if unsafe { self.dev12.CreateQueryHeap(&query, &mut heap) }.is_ok() {
                self.mpm.stamps = heap;
            }
        }
        // LIQUID_PROFILE: its dispatches timed one by one
        if self.mpm.profile.is_none() && self.profile.is_some() {
            let count = crate::mpm::PROFILE_STAMPS * SLOTS as u32;
            let query = D3D12_QUERY_HEAP_DESC { Type: D3D12_QUERY_HEAP_TYPE_TIMESTAMP, Count: count, NodeMask: 0 };
            let mut heap: Option<ID3D12QueryHeap> = None;
            if unsafe { self.dev12.CreateQueryHeap(&query, &mut heap) }.is_ok() {
                if let (Some(heap), Some(rb)) = (heap, Self::make_buffer(&self.dev12, u64::from(count) * 8, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST)) {
                    let mut mapped: *mut c_void = std::ptr::null_mut();
                    if unsafe { rb.Map(0, None, Some(&mut mapped)) }.is_ok() && !mapped.is_null() {
                        self.mpm.profile = Some(crate::mpm::Profile::new(heap, rb, mapped as *const u8, SLOTS));
                    }
                }
            }
        }
        true
    }

    fn release_debug(&mut self) {
        if let Some(d) = self.debug.take() {
            self.retired_views.push_back((self.records, d.srv));
            self.retire(Some(d.tex12));
            self.retire(Some(d.depth));
        }
        self.write_debug_uav(None);
        self.debug_shown = false;
        PUBLISHED.debug_srv.store(std::ptr::null_mut(), std::sync::atomic::Ordering::Relaxed);
        PUBLISHED.debug_width.store(0, std::sync::atomic::Ordering::Relaxed);
        PUBLISHED.debug_height.store(0, std::sync::atomic::Ordering::Relaxed);
    }

    /// Everything but the pipelines, the query heap and the readback buffer goes (the liquid off, or long without liquid);
    /// made again (empty) when needed
    /// (2026-12-14: dry traces last the whole H and beyond) No liquid for a while, but dry traces (or liquid soaked
    /// into cloth) on the atlas: all goes but the atlas - released with the rest, a trace was gone ten seconds after its
    /// film had dried
    fn release_but_atlas(&mut self, why: &str) {
        let before = self.memory[0];
        for l in 0..LAYERS {
            self.retire_layer(l);
        }
        self.release_mpm();
        self.release_debug();
        self.release_surface();
        for i in 0..SLOTS {
            if let Some(u) = self.upload[i].take() {
                self.retire(Some(u.buffer));
            }
        }
        state::shared().clear_requested = true;
        PUBLISHED.stat(counter::COUNT + 2, 0);
        log(&format!("liquid: memory released ({why}; the atlas kept: {:.3} mL dry traces, {:.3} mL soaked in): of {:.1} MB of video memory", self.ledger.residue * 1e6, self.ledger.soaked * 1e6, before as f64 / 1048576.0));
    }

    fn release_all(&mut self, why: &str) {
        let any = self.layers.iter().any(|l| l.bufs.is_some())
            || self.debug.is_some()
            || self.atlas.is_some()
            || self.surface.is_some()
            || self.upload.iter().any(Option::is_some)
            || self.mpm.buffer.is_some();
        if !any {
            return;
        }
        let before = self.memory[0];
        for l in 0..LAYERS {
            self.retire_layer(l);
        }
        self.release_mpm();
        self.release_debug();
        self.release_surface();
        self.release_atlas(why);
        for i in 0..SLOTS {
            if let Some(u) = self.upload[i].take() {
                self.retire(Some(u.buffer));
            }
        }
        state::shared().clear_requested = true; // a fresh start when it comes back
        PUBLISHED.stat(counter::COUNT + 2, 0);
        log(&format!("liquid: memory released ({why}): {:.1} MB of video memory", before as f64 / 1048576.0));
    }

    // ---- views in the bridge's heap

    fn slot_handle(&self, slot: u32) -> D3D12_CPU_DESCRIPTOR_HANDLE {
        let mut handle = unsafe { self.heap.GetCPUDescriptorHandleForHeapStart() };
        handle.ptr += (self.layout.liquid + slot) as usize * self.descriptor_size as usize;
        handle
    }

    fn write_debug_uav(&self, texture: Option<&ID3D12Resource>) {
        let uav = D3D12_UNORDERED_ACCESS_VIEW_DESC {
            Format: DXGI_FORMAT_R8G8B8A8_UNORM,
            ViewDimension: D3D12_UAV_DIMENSION_TEXTURE2D,
            Anonymous: D3D12_UNORDERED_ACCESS_VIEW_DESC_0 { Texture2D: D3D12_TEX2D_UAV { MipSlice: 0, PlaneSlice: 0 } },
        };
        unsafe { self.dev12.CreateUnorderedAccessView(texture, None::<&ID3D12Resource>, Some(&uav), self.slot_handle(0)) };
    }

    /// P2: slots 5 - 7, the surface's work buffer (raw) and its two textures; null views while there is none
    fn write_surface_views(&self, targets: Option<&SurfaceTargets>) {
        let words = targets.map_or(1, |t| t.width * t.height * 6);
        let raw = D3D12_UNORDERED_ACCESS_VIEW_DESC {
            Format: DXGI_FORMAT_R32_TYPELESS,
            ViewDimension: D3D12_UAV_DIMENSION_BUFFER,
            Anonymous: D3D12_UNORDERED_ACCESS_VIEW_DESC_0 {
                Buffer: D3D12_BUFFER_UAV { FirstElement: 0, NumElements: words, StructureByteStride: 0, CounterOffsetInBytes: 0, Flags: D3D12_BUFFER_UAV_FLAG_RAW },
            },
        };
        let texture = |format| D3D12_UNORDERED_ACCESS_VIEW_DESC {
            Format: format,
            ViewDimension: D3D12_UAV_DIMENSION_TEXTURE2D,
            Anonymous: D3D12_UNORDERED_ACCESS_VIEW_DESC_0 { Texture2D: D3D12_TEX2D_UAV { MipSlice: 0, PlaneSlice: 0 } },
        };
        unsafe {
            self.dev12.CreateUnorderedAccessView(targets.map(|t| &t.work), None::<&ID3D12Resource>, Some(&raw), self.slot_handle(5));
            self.dev12.CreateUnorderedAccessView(targets.map(|t| &t.a12), None::<&ID3D12Resource>, Some(&texture(DXGI_FORMAT_R16G16B16A16_FLOAT)), self.slot_handle(6));
            self.dev12.CreateUnorderedAccessView(targets.map(|t| &t.b12), None::<&ID3D12Resource>, Some(&texture(DXGI_FORMAT_R8G8B8A8_UNORM)), self.slot_handle(7));
        }
    }

    /// P2: the surface's targets at this size (made again when the depth's size changes; the old views live a while
    /// longer: Unity may hold them this frame)
    fn ensure_surface(&mut self, width: u32, height: u32) -> bool {
        if self.surface.as_ref().is_some_and(|t| t.width == width && t.height == height) {
            return true;
        }
        if self.surface_failed {
            return false;
        }
        self.release_surface();
        let a = self.shared_texture(width, height, DXGI_FORMAT_R16G16B16A16_FLOAT);
        let b = if a.is_some() { self.shared_texture(width, height, DXGI_FORMAT_R8G8B8A8_UNORM) } else { None };
        let work = if b.is_some() { self.uav_buffer(u64::from(width) * u64::from(height) * 24) } else { None };
        let (Some((a11, a12, a_srv)), Some((b11, b12, b_srv)), Some(work)) = (a, b, work) else {
            log(&format!("liquid: the liquid surface's textures ({width}x{height}) could not be made: no liquid surface"));
            self.surface_failed = true;
            return false;
        };
        self.own(&a12, LEDGER_LIQUID); // the shared textures (made by D3D11: the same memory)
        self.own(&b12, LEDGER_LIQUID);
        let targets = SurfaceTargets { _a11: a11, a12, a_srv, _b11: b11, b12, b_srv, work, width, height };
        self.write_surface_views(Some(&targets));
        self.surface = Some(targets);
        log(&format!("liquid: liquid surface {width} x {height} ({:.1} MB)", f64::from(width * height) * 36.0 / 1048576.0));
        true
    }

    fn release_surface(&mut self) {
        if let Some(t) = self.surface.take() {
            self.retired_views.push_back((self.records, t.a_srv));
            self.retired_views.push_back((self.records, t.b_srv));
            self.retire(Some(t.a12));
            self.retire(Some(t.b12));
            self.retire(Some(t.work));
        }
        self.write_surface_views(None);
        use std::sync::atomic::Ordering::Relaxed;
        PUBLISHED.surface_a.store(std::ptr::null_mut(), Relaxed);
        PUBLISHED.surface_b.store(std::ptr::null_mut(), Relaxed);
        PUBLISHED.surface_width.store(0, Relaxed);
        PUBLISHED.surface_height.store(0, Relaxed);
    }

    fn write_atlas_views(&self, texture: Option<&ID3D12Resource>, format: DXGI_FORMAT) {
        let uav = D3D12_UNORDERED_ACCESS_VIEW_DESC {
            Format: format,
            ViewDimension: D3D12_UAV_DIMENSION_TEXTURE2D,
            Anonymous: D3D12_UNORDERED_ACCESS_VIEW_DESC_0 { Texture2D: D3D12_TEX2D_UAV { MipSlice: 0, PlaneSlice: 0 } },
        };
        unsafe { self.dev12.CreateUnorderedAccessView(texture, None::<&ID3D12Resource>, Some(&uav), self.slot_handle(1)) };
        // the same texture for the ray tracing's hits (the global table's range, P1 with the main line)
        let srv = D3D12_SHADER_RESOURCE_VIEW_DESC {
            Format: format,
            ViewDimension: D3D12_SRV_DIMENSION_TEXTURE2D,
            Shader4ComponentMapping: D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING,
            Anonymous: D3D12_SHADER_RESOURCE_VIEW_DESC_0 {
                Texture2D: D3D12_TEX2D_SRV { MostDetailedMip: 0, MipLevels: 1, PlaneSlice: 0, ResourceMinLODClamp: 0.0 },
            },
        };
        unsafe { self.dev12.CreateShaderResourceView(texture, Some(&srv), self.slot_handle(2)) };
    }

    /// The atlas' liquid types (heap slot liquid + 8, u5 space13; a null view while there are none: reads 0, writes dropped)
    fn write_types_view(&self, texture: Option<&ID3D12Resource>) {
        let uav = D3D12_UNORDERED_ACCESS_VIEW_DESC {
            Format: DXGI_FORMAT_R8G8B8A8_UNORM,
            ViewDimension: D3D12_UAV_DIMENSION_TEXTURE2D,
            Anonymous: D3D12_UNORDERED_ACCESS_VIEW_DESC_0 { Texture2D: D3D12_TEX2D_UAV { MipSlice: 0, PlaneSlice: 0 } },
        };
        unsafe { self.dev12.CreateUnorderedAccessView(texture, None::<&ID3D12Resource>, Some(&uav), self.slot_handle(8)) };
    }

    /// Whether a shader can read and write this format through a UAV (typed loads and stores)
    fn typed_uav(&self, format: DXGI_FORMAT) -> bool {
        let mut support = D3D12_FEATURE_DATA_FORMAT_SUPPORT { Format: format, ..Default::default() };
        let checked = unsafe {
            self.dev12.CheckFeatureSupport(
                D3D12_FEATURE_FORMAT_SUPPORT,
                (&mut support as *mut D3D12_FEATURE_DATA_FORMAT_SUPPORT).cast(),
                std::mem::size_of_val(&support) as u32,
            )
        };
        checked.is_ok()
            && (support.Support2.0 & D3D12_FORMAT_SUPPORT2_UAV_TYPED_LOAD.0) != 0
            && (support.Support2.0 & D3D12_FORMAT_SUPPORT2_UAV_TYPED_STORE.0) != 0
    }

    fn write_wet_records_view(&self, buffer: Option<&ID3D12Resource>) {
        let srv = D3D12_SHADER_RESOURCE_VIEW_DESC {
            Format: DXGI_FORMAT_UNKNOWN,
            ViewDimension: D3D12_SRV_DIMENSION_BUFFER,
            Shader4ComponentMapping: D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING,
            Anonymous: D3D12_SHADER_RESOURCE_VIEW_DESC_0 {
                Buffer: D3D12_BUFFER_SRV {
                    FirstElement: 0,
                    NumElements: if buffer.is_some() { MAX_WET_RECORDS * 2 } else { 1 },
                    StructureByteStride: 16,
                    Flags: D3D12_BUFFER_SRV_FLAG_NONE,
                },
            },
        };
        unsafe { self.dev12.CreateShaderResourceView(buffer, Some(&srv), self.slot_handle(3)) };
    }

    /// P1b: the geometry map's view (heap slot liquid + 4; a null view while there is none)
    fn write_geom_view(&self, texture: Option<&ID3D12Resource>) {
        let srv = D3D12_SHADER_RESOURCE_VIEW_DESC {
            Format: DXGI_FORMAT_R32_UINT,
            ViewDimension: D3D12_SRV_DIMENSION_TEXTURE2D,
            Shader4ComponentMapping: D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING,
            Anonymous: D3D12_SHADER_RESOURCE_VIEW_DESC_0 {
                Texture2D: D3D12_TEX2D_SRV { MostDetailedMip: 0, MipLevels: 1, PlaneSlice: 0, ResourceMinLODClamp: 0.0 },
            },
        };
        unsafe { self.dev12.CreateShaderResourceView(texture, Some(&srv), self.slot_handle(4)) };
    }

    /// P1b: the geometry map, a render target the film's kernels read (kept in NON_PIXEL_SHADER_RESOURCE between draws)
    fn geom_texture(&mut self, size: u32) -> Option<ID3D12Resource> {
        let heap = D3D12_HEAP_PROPERTIES { Type: D3D12_HEAP_TYPE_DEFAULT, ..Default::default() };
        let desc = D3D12_RESOURCE_DESC {
            Dimension: D3D12_RESOURCE_DIMENSION_TEXTURE2D,
            Alignment: 0,
            Width: u64::from(size),
            Height: size,
            DepthOrArraySize: 1,
            MipLevels: 1,
            Format: DXGI_FORMAT_R32_UINT,
            SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
            Layout: D3D12_TEXTURE_LAYOUT_UNKNOWN,
            Flags: D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET,
        };
        let clear = D3D12_CLEAR_VALUE { Format: DXGI_FORMAT_R32_UINT, Anonymous: D3D12_CLEAR_VALUE_0 { Color: [0.0; 4] } };
        let mut out: Option<ID3D12Resource> = None;
        unsafe {
            self.dev12.CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, Some(&clear), &mut out)
        }
        .ok()?;
        let r = out?;
        self.own(&r, LEDGER_LIQUID);
        Some(r)
    }

    /// A texture made by D3D11 and opened by D3D12 (the direction that works, see RTBridge.cpp), with its D3D11 view
    fn shared_texture(&self, width: u32, height: u32, format: DXGI_FORMAT) -> Option<(ID3D11Texture2D, ID3D12Resource, ID3D11ShaderResourceView)> {
        let dev11 = self.dev11.as_ref()?;
        let desc = D3D11_TEXTURE2D_DESC {
            Width: width,
            Height: height,
            MipLevels: 1,
            ArraySize: 1,
            Format: format,
            SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
            Usage: D3D11_USAGE_DEFAULT,
            BindFlags: (D3D11_BIND_SHADER_RESOURCE.0 | D3D11_BIND_UNORDERED_ACCESS.0) as u32,
            CPUAccessFlags: 0,
            MiscFlags: (D3D11_RESOURCE_MISC_SHARED.0 | D3D11_RESOURCE_MISC_SHARED_NTHANDLE.0) as u32,
        };
        unsafe {
            let mut tex11: Option<ID3D11Texture2D> = None;
            dev11.CreateTexture2D(&desc, None, Some(&mut tex11)).ok()?;
            let tex11 = tex11?;
            let shared: IDXGIResource1 = tex11.cast().ok()?;
            let handle = shared.CreateSharedHandle(None, DXGI_SHARED_RESOURCE_READ.0 | DXGI_SHARED_RESOURCE_WRITE.0, PCWSTR::null()).ok()?;
            let mut tex12: Option<ID3D12Resource> = None;
            let opened = self.dev12.OpenSharedHandle(handle, &mut tex12);
            let _ = CloseHandle(handle);
            opened.ok()?;
            let tex12 = tex12?;
            let mut srv: Option<ID3D11ShaderResourceView> = None;
            dev11.CreateShaderResourceView(&tex11, None, Some(&mut srv)).ok()?;
            Some((tex11, tex12, srv?))
        }
    }

    /// Half the depth's size (a quarter on the low tier)
    fn ensure_debug_texture(&mut self, width: u32, height: u32) -> bool {
        if self.debug.as_ref().is_some_and(|d| d.width == width && d.height == height) {
            return true;
        }
        if self.debug_failed {
            return false;
        }
        if self.debug.is_some() {
            self.release_debug(); // a new size (the old view lives a while longer: Unity may still hold it this frame)
        }
        let texture = self.shared_texture(width, height, DXGI_FORMAT_R8G8B8A8_UNORM);
        let depth = if texture.is_some() { self.uav_buffer(u64::from(width) * u64::from(height) * 4) } else { None };
        let (Some((tex11, tex12, srv)), Some(depth)) = (texture, depth) else {
            log(&format!("liquid: the debug texture ({width}x{height}) could not be made: no debug points"));
            self.debug_failed = true;
            self.write_debug_uav(None);
            return false;
        };
        self.own(&tex12, LEDGER_LIQUID); // the shared texture (made by D3D11: the same memory)
        self.write_debug_uav(Some(&tex12));
        self.debug = Some(DebugTexture { _tex11: tex11, tex12, srv, depth, width, height });
        true
    }

    // ---- P1: the wetness atlas

    /// The atlas of this tier: a texture both devices share (Unity's shaders read it), the deposits' table, the tile map
    fn ensure_atlas(&mut self, tier_index: u32) -> bool {
        if self.atlas.is_some() && self.packer.tier == tier_index as usize {
            return true;
        }
        if self.atlas_failed {
            return false;
        }
        if self.atlas.is_some() {
            self.release_atlas("a new tier");
        }
        let tier = ATLAS_TIERS[tier_index as usize];
        // typed UAV loads of this format (every D3D12 GPU of the last years; checked all the same)
        let mut support = D3D12_FEATURE_DATA_FORMAT_SUPPORT { Format: tier.format, ..Default::default() };
        let checked = unsafe {
            self.dev12.CheckFeatureSupport(
                D3D12_FEATURE_FORMAT_SUPPORT,
                (&mut support as *mut D3D12_FEATURE_DATA_FORMAT_SUPPORT).cast(),
                std::mem::size_of_val(&support) as u32,
            )
        };
        if checked.is_err()
            || (support.Support2.0 & D3D12_FORMAT_SUPPORT2_UAV_TYPED_LOAD.0) == 0
            || (support.Support2.0 & D3D12_FORMAT_SUPPORT2_UAV_TYPED_STORE.0) == 0
        {
            log("liquid: this GPU cannot read and write the wetness atlas' format (typed UAV loads): no surface wetness");
            self.atlas_failed = true;
            return false;
        }
        let tiles = tier.size / RECT_TILE;
        let texture = self.shared_texture(tier.size, tier.size, tier.format);
        let deposits = if texture.is_some() { self.uav_buffer(u64::from(DEPOSIT_SIZE) * DEPOSIT_STRIDE) } else { None };
        let tile_map = if deposits.is_some() { self.uav_buffer(u64::from(tiles) * u64::from(tiles) * 4) } else { None };
        let wet_records = if tile_map.is_some() {
            self.buffer(u64::from(MAX_WET_RECORDS) * 32, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE)
        } else {
            None
        };
        // P1b: the geometry map, the flowing tiles, the film's work buffer, the indirect arguments
        let geom = if wet_records.is_some() { self.geom_texture(tier.size) } else { None };
        let film_tiles = if geom.is_some() { self.uav_buffer(FILM_TILES_BYTES) } else { None };
        let film = if film_tiles.is_some() { self.uav_buffer(u64::from(tier.film_tiles) * 256 * FILM_TEXEL_BYTES) } else { None };
        let args = if film.is_some() {
            self.buffer(256, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COMMON)
        } else {
            None
        };
        let made = (texture, deposits.clone(), tile_map.clone(), wet_records.clone(), geom.clone(), film_tiles.clone(), film.clone(), args.clone());
        let (Some((tex11, tex12, srv)), Some(deposits), Some(tile_map), Some(wet_records), Some(geom), Some(film_tiles), Some(film), Some(args)) = made
        else {
            log(&format!("liquid: the wetness atlas ({0} x {0}) could not be made: no surface wetness", tier.size));
            self.atlas_failed = true;
            for r in [deposits, tile_map, wet_records, geom, film_tiles, film, args] {
                self.drop_now(r);
            }
            return false;
        };
        self.own(&tex12, LEDGER_LIQUID);
        // the liquid of each texel's films (design section 50): without it the atlas still works, the films' liquid unknown
        let types = if self.typed_uav(DXGI_FORMAT_R8G8B8A8_UNORM) { self.shared_texture(tier.size, tier.size, DXGI_FORMAT_R8G8B8A8_UNORM) } else { None };
        if types.is_none() {
            log("liquid: no texture for the films' liquid types (R8G8 in a shader): the atlas without them");
        }
        if let Some((_, t12, _)) = &types {
            self.own(t12, LEDGER_LIQUID);
        }
        self.write_types_view(types.as_ref().map(|t| &t.1));
        PUBLISHED.atlas_types_srv.store(types.as_ref().map_or(std::ptr::null_mut(), |t| t.2.as_raw()), std::sync::atomic::Ordering::Relaxed);
        self.write_atlas_views(Some(&tex12), tier.format);
        self.write_wet_records_view(Some(&wet_records));
        self.write_geom_view(Some(&geom));
        unsafe { self.dev12.CreateRenderTargetView(&geom, None, self.rtv_heap.GetCPUDescriptorHandleForHeapStart()) };
        self.rastered.clear();
        PUBLISHED.atlas_srv.store(srv.as_raw(), std::sync::atomic::Ordering::Relaxed);
        self.atlas = Some(AtlasTexture { _tex11: tex11, tex12, srv, deposits, tile_map, wet_records, geom, film_tiles, film, args, types });
        self.packer.tier = tier_index as usize;
        self.packer.reset();
        self.packer.clear = true;
        self.packer.tile_map_dirty = true;
        use std::sync::atomic::Ordering::Relaxed;
        PUBLISHED.atlas_width.store(tier.size as i32, Relaxed);
        PUBLISHED.atlas_height.store(tier.size as i32, Relaxed);
        PUBLISHED.atlas_encoding.store(tier.encoding as i32, Relaxed);
        PUBLISHED.atlas_generation.fetch_add(1, Relaxed);
        self.publish_rects();
        let flags = self.atlas.as_ref().map_or(0, |a| unsafe { a.tex12.GetDesc() }.Flags.0);
        log(&format!(
            "liquid: wetness atlas {0} x {0} ({1}, {2:.0} MB; D3D12 resource flags 0x{3:x})",
            tier.size,
            if tier.encoding > 0.5 { "8 bits, films log-encoded" } else { "half floats" },
            f64::from(tier.size) * f64::from(tier.size) * if tier.encoding > 0.5 { 4.0 } else { 8.0 } / 1048576.0,
            flags
        ));
        true
    }

    fn release_atlas(&mut self, why: &str) {
        let Some(a) = self.atlas.take() else {
            return;
        };
        self.atlas_readable = false;
        self.retired_views.push_back((self.records, a.srv));
        self.retire(Some(a.tex12));
        self.retire(Some(a.deposits));
        self.retire(Some(a.tile_map));
        self.retire(Some(a.wet_records));
        for r in [a.geom, a.film_tiles, a.film, a.args] {
            self.retire(Some(r));
        }
        if let Some((_tex11, t12, srv)) = a.types {
            self.retired_views.push_back((self.records, srv));
            self.retire(Some(t12));
        }
        self.write_types_view(None);
        PUBLISHED.atlas_types_srv.store(std::ptr::null_mut(), std::sync::atomic::Ordering::Relaxed);
        self.write_atlas_views(None, DXGI_FORMAT_R8G8B8A8_UNORM);
        self.write_wet_records_view(None);
        self.write_geom_view(None);
        self.rastered.clear();
        self.wet_tiles = 0;
        self.drops_waiting = 0;
        self.packer.reset();
        self.requested.clear();
        use std::sync::atomic::Ordering::Relaxed;
        PUBLISHED.atlas_srv.store(std::ptr::null_mut(), Relaxed);
        PUBLISHED.atlas_width.store(0, Relaxed);
        PUBLISHED.atlas_height.store(0, Relaxed);
        PUBLISHED.atlas_generation.fetch_add(1, Relaxed);
        self.publish_rects();
        self.ledger.atlas_gone();
        self.ledger.publish();
        log(&format!("liquid: wetness atlas released ({why})"));
    }

    /// (2026-11-18, lq_reset) What a scene just entered has: no wetness atlas (made anew with the frame's settings, its
    /// rectangles packed afresh at the tier's own density), nothing from the frames before read back (their counters, films
    /// and room requests were the old liquid's: a slot read back after the reset filled the ledger and the rectangles wanted
    /// with them), the clocks unknown, the emitters' last places and the turbid liquid forgotten, the ledger at nought. The
    /// particles go by the clear that comes with it; the AMPM worker's seed, jet widths and logs by the flag handed on
    fn reset_all(&mut self) {
        self.release_atlas("reset");
        // the liquid surface's targets too (a scene just entered has none: made with the first particles)
        self.release_surface();
        self.surface_quiet = 0;
        self.packer = Packer::default();
        self.requested.clear();
        self.rastered.clear();
        self.wet_tiles = 0;
        self.drops_waiting = 0;
        // the films' clock from nought, their update every 4th frame counted from this one as from a new process' first
        self.atlas_clock = 0.0;
        self.atlas_cadence = self.records.wrapping_sub(1);
        for slot in 0..SLOTS {
            self.slot_atlas[slot] = false;
            self.slot_atlas_update[slot] = false;
            self.slot_left[slot] = false;
            self.slot_bricks[slot] = (false, 0.0, 0.0);
            for layer in self.layers.iter_mut() {
                layer.slot_ran[slot] = false;
            }
        }
        self.ampm_left = [0; 4];
        self.last_emitter_pos.clear();
        self.turbid_type = None;
        self.sim_time_known = false;
        self.last_time_known = false;
        self.sim_elapsed = 0.0;
        self.ampm_frames = 0;
        self.ampm_quiet = u32::MAX;
        self.ledger = Ledger::default();
        self.ledger.publish();
        self.publish_rects();
        self.ampm_reset = true;
        log("liquid: reset (as a scene just entered)");
    }

    /// A mesh's surface area (m2), from its own triangles (cached while its triangles stay)
    fn mesh_area(&mut self, o: &LqRecordOwner) -> f32 {
        if o.vertices.is_null() || o.indices.is_null() {
            return 0.0;
        }
        let key = o.indices as usize;
        if let Some((at, area)) = self.areas.get(&o.mesh) {
            if *at == key {
                return area * o.area_scale;
            }
        }
        let v = o.vertices();
        let t = o.indices();
        let vertex_count = v.len() / 3;
        let mut area = 0.0f64;
        for tri in t.chunks_exact(3) {
            let (a, b, c) = (tri[0] as usize, tri[1] as usize, tri[2] as usize);
            if a >= vertex_count || b >= vertex_count || c >= vertex_count {
                continue;
            }
            let p = |i: usize, k: usize| f64::from(v[i * 3 + k]);
            let (ux, uy, uz) = (p(b, 0) - p(a, 0), p(b, 1) - p(a, 1), p(b, 2) - p(a, 2));
            let (wx, wy, wz) = (p(c, 0) - p(a, 0), p(c, 1) - p(a, 1), p(c, 2) - p(a, 2));
            let (cx, cy, cz) = (uy * wz - uz * wy, uz * wx - ux * wz, ux * wy - uy * wx);
            area += 0.5 * (cx * cx + cy * cy + cz * cz).sqrt();
        }
        if self.areas.len() > 8192 {
            self.areas.clear();
        }
        self.areas.insert(o.mesh, (key, area as f32));
        area as f32 * o.area_scale
    }

    fn allocate_rects(&mut self, owners: &[LqRecordOwner]) {
        let meshes: Vec<MeshUse> = owners
            .iter()
            .map(|o| MeshUse {
                mesh: o.mesh,
                traced: o.slot != NO_SLOT && (o.kind & 4) != 0,
                room: o.room != 0,
                uv1: o.uv1 != 0,
                cover: crate::gpu::RECT_UV_COVER,
                scale: 1.0,
            })
            .collect();
        let mut meshes = meshes;
        {
            let shared = state::shared();
            for m in &mut meshes {
                if let Some(&(cover, scale)) = shared.mesh_density.get(&m.mesh) {
                    m.cover = cover;
                    m.scale = scale;
                }
            }
        }
        let mut requested = std::mem::take(&mut self.requested);
        let mut packer = std::mem::take(&mut self.packer);
        // wet films or soaked cloth in it (the ledger's last reading): not packed again (atlas.rs)
        packer.keep = self.ledger.film + self.ledger.soaked > 0.0;
        let outcome = packer.allocate(&meshes, self.records, &mut requested, &mut |r| self.mesh_area(&owners[r]));
        self.packer = packer;
        self.requested = requested;
        let Some(line) = outcome else {
            return; // nothing new wanted a rectangle
        };
        if let Some(line) = line {
            log(&line);
        }
        if std::mem::take(&mut self.packer.repacked) {
            PUBLISHED.atlas_generation.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
        }
        self.publish_rects();
    }

    fn take_surface_requests(&mut self) -> Vec<SurfaceRequest> {
        let mut out = Vec::new();
        let mut shared = state::shared();
        let mut keep = Vec::new();
        let (mut films, mut traces) = (0, 0);
        for mut r in shared.surface_requests.drain(..) {
            let has = self.packer.rects.contains_key(&r.mesh);
            let trace = r.clear < 0.0;
            if has && ((!trace && films < 16) || (trace && traces < 2048)) {
                if trace {
                    traces += 1;
                } else {
                    films += 1;
                }
                out.push(r);
            } else if trace && has {
                keep.push(r); // (a trace's rectangle waiting for its turn: not aged)
            } else {
                r.age += 1;
                if r.age < 300 {
                    keep.push(r);
                    if !self.packer.rects.contains_key(&r.mesh) && self.requested.len() < 256 {
                        self.requested.insert(r.mesh); // a room mesh: given a rectangle like one the liquid reached
                    }
                }
            }
        }
        shared.surface_requests = keep;
        out
    }

    /// The rectangles for Unity (each renderer's _KKSU_WetRect: uv scale and offset in the atlas)
    fn publish_rects(&self) {
        let (ids, st, uv_sets) = self.packer.published();
        let mut shared = state::shared();
        shared.rect_ids = ids;
        shared.rect_st = st;
        shared.rect_uv_sets = uv_sets;
    }

    /// The atlas' commands (after the substeps): a clear for a new packing, the tile map, this frame's deposits, the
    /// surface deposits asked for, every few frames the films' and soaked materials' update
    #[allow(clippy::too_many_arguments)]
    fn record_atlas(
        &mut self,
        list: &ID3D12GraphicsCommandList4,
        step: &[u32; 8],
        deposits: &[LayerBind],
        anchor: &LayerBind,
        surface: &[SurfaceRequest],
        update_dt: f32,
        owners: &[LqRecordOwner],
        film_substeps: u32,
        frame_cbv: u64,
        heap_start: D3D12_GPU_DESCRIPTOR_HANDLE,
        mpm_groups: u32,
        ampm_left: Option<(u64, u64)>,
        step_records: u32,
    ) -> bool {
        let Some(tex12) = self.atlas.as_ref().map(|a| a.tex12.clone()) else {
            return false;
        };
        let types12 = self.atlas.as_ref().and_then(|a| a.types.as_ref().map(|t| t.1.clone()));
        let size = ATLAS_TIERS[self.packer.tier].size;
        // P1b: the geometry map first (a new packing clears it with the atlas)
        self.rasterize(list, owners, self.packer.clear, frame_cbv, heap_start);
        unsafe { list.ResourceBarrier(&[transition(&tex12, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS)]) };
        if let Some(t) = &types12 {
            unsafe { list.ResourceBarrier(&[transition(t, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS)]) };
        }
        let cleared = self.packer.clear;
        if self.packer.clear {
            dispatch(list, &self.pso[Kernel::AtlasClear as usize], step, size.div_ceil(8), size.div_ceil(8));
            self.packer.clear = false;
            self.ledger.atlas_gone();
        }
        if self.packer.tile_map_dirty {
            self.upload_tile_map(list);
        }
        let left_ran = ampm_left.is_some();
        if !deposits.is_empty() || mpm_groups > 0 || left_ran {
            // each layer's particles leave their deposits (with its constants and buffers), applied together
            dispatch(list, &self.pso[Kernel::DepositClear as usize], step, DEPOSIT_SIZE / GROUP, 1);
            // the columns' footprints first, every layer's: the film under them is shared among all that are over it
            for b in deposits {
                bind_layer(list, b);
                let mut st = *step;
                st[3] = b.half;
                dispatch(list, &self.pso[Kernel::DepositWeights as usize], &st, b.groups, 1);
            }
            for b in deposits {
                bind_layer(list, b);
                let mut st = *step;
                st[3] = b.half;
                dispatch(list, &self.pso[Kernel::Deposit as usize], &st, b.groups, 1);
            }
            bind_layer(list, anchor);
            // (section 81) the MPM liquid thinner than a particle on its surfaces: film
            if mpm_groups > 0 {
                dispatch(list, &self.pso[Kernel::MpmFilm as usize], step, mpm_groups, 1);
            }
            // (section 85, 2026-11-17) AMPM's liquid that left its box on a surface: film there (the snapshot at u17, the
            // bridge's mark on it at u7; the layer bound again after)
            if let Some((snap, mark)) = ampm_left {
                unsafe {
                    list.SetComputeRootUnorderedAccessView(8 + 7, mark);
                    list.SetComputeRootUnorderedAccessView(8 + 17, snap);
                }
                let threads = crate::ampm::LEFT_CAP as u32 + crate::ampm_rt::LEFT_RETRY_CAP;
                dispatch(list, &self.pso[Kernel::AmpmLeftovers as usize], step, threads.div_ceil(GROUP), 1);
                dispatch(list, &self.pso[Kernel::AmpmLeftoversDone as usize], step, 1, 1);
                // (diagnostics, LIQUID_AMPM_MOTION_PROBE=1) how far the moving records moved since the last frame
                if motion_probe_on() {
                    let records = step_records.max(1);
                    let mut st = *step;
                    st[1] = 0;
                    dispatch(list, &self.pso[Kernel::AmpmMotionProbe as usize], &st, 1, 1);
                    st[1] = 1;
                    dispatch(list, &self.pso[Kernel::AmpmMotionProbe as usize], &st, records, 1);
                }
                bind_layer(list, anchor);
            }
            dispatch(list, &self.pso[Kernel::DepositApply as usize], step, DEPOSIT_SIZE / GROUP, 1);
        }
        for r in surface {
            let Some(&rect) = self.packer.rects.get(&r.mesh) else {
                continue;
            };
            let u0 = r.u0.min(r.u1).clamp(0.0, 1.0);
            let u1 = r.u0.max(r.u1).clamp(0.0, 1.0);
            let v0 = r.v0.min(r.v1).clamp(0.0, 1.0);
            let v1 = r.v0.max(r.v1).clamp(0.0, 1.0);
            let x0 = rect.x + (u0 * rect.w as f32) as u32;
            let y0 = rect.y + (v0 * rect.h as f32) as u32;
            let w = (((u1 - u0) * rect.w as f32) as u32).max(1);
            let h = (((v1 - v0) * rect.h as f32) as u32).max(1);
            let request = [
                x0,
                y0,
                w.min(rect.x + rect.w - x0),
                h.min(rect.y + rect.h - y0),
                r.clear.max(0.0).to_bits(),
                r.turbid.max(0.0).to_bits(),
                // the films' liquids (+ 1; design section 50): a clear film water's, a turbid one the turbid liquid emitted
                // last (the atlas' turbid film is that liquid's: section 30), unknown before any
                // (a kept trace written back - clear < 0 -: all ones, the turbid value the residue to add)
                if r.clear < 0.0 { u32::MAX } else { 1 },
                self.turbid_type.map_or(0, |t| t as u32 + 1),
            ];
            unsafe {
                list.SetPipelineState(&self.pso[Kernel::SurfaceDeposit as usize]);
                list.SetComputeRoot32BitConstants(1, 8, request.as_ptr().cast(), 0);
                list.Dispatch(request[2].div_ceil(8), request[3].div_ceil(8), 1);
                list.ResourceBarrier(&[uav_barrier()]);
            }
        }
        let written = cleared || !deposits.is_empty() || !surface.is_empty() || update_dt > 0.0;
        if update_dt > 0.0 {
            // the wet tiles: cleared, marked by LiquidAtlasUpdate, listed (their count read back: films that still change keep
            // the atlas running without particles)
            let tiles = (size / RECT_TILE) * (size / RECT_TILE);
            dispatch(list, &self.pso[Kernel::TileWetClear as usize], step, tiles.div_ceil(GROUP), 1);
            dispatch(list, &self.pso[Kernel::AtlasUpdate as usize], step, size.div_ceil(8), size.div_ceil(8));
            dispatch(list, &self.pso[Kernel::TileList as usize], step, tiles.div_ceil(GROUP), 1);
            if film_substeps > 0 {
                self.record_film(list, step, film_substeps);
            }
        }
        if written {
            // the texels round each uv island with no surface under them get their nearest surface texel's values, for the
            // shaders' filtering only (design section 49): no liquid is there, and nothing that simulates reads them
            dispatch(list, &self.pso[Kernel::AtlasGutter as usize], step, size.div_ceil(8), size.div_ceil(8));
        }
        // readable by the ray tracing passes that follow; end_frame (after them) hands it back to Direct3D 11 (COMMON). The
        // types only Unity reads: back to it now
        unsafe {
            list.ResourceBarrier(&[transition(&tex12, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE)])
        };
        if let Some(t) = &types12 {
            unsafe { list.ResourceBarrier(&[transition(t, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON)]) };
        }
        self.atlas_readable = true;
        left_ran
    }

    /// P1b: the meshes with a rectangle drawn into the geometry map by their texture coordinates: those not drawn yet, or
    /// drawn with another slot, triangle count or uv set (all of them after a new packing, which clears the map)
    fn rasterize(&mut self, list: &ID3D12GraphicsCommandList4, owners: &[LqRecordOwner], full_clear: bool, frame_cbv: u64, heap_start: D3D12_GPU_DESCRIPTOR_HANDLE) {
        let Some(geom) = self.atlas.as_ref().map(|a| a.geom.clone()) else {
            return;
        };
        if full_clear {
            self.rastered.clear();
        }
        let mut draws = Vec::new();
        let mut seen = HashSet::new();
        for o in owners {
            if o.mesh == 0 || o.slot == NO_SLOT || (o.kind & 4) == 0 || !seen.insert(o.mesh) {
                continue;
            }
            let Some(&rect) = self.packer.rects.get(&o.mesh) else {
                continue;
            };
            let key = (o.slot, o.index_count / 3, rect.uv_set);
            if key.1 == 0 || self.rastered.get(&o.mesh) == Some(&key) {
                continue;
            }
            draws.push((o.mesh, key, rect));
        }
        if !full_clear && draws.is_empty() {
            return;
        }
        let size = ATLAS_TIERS[self.packer.tier].size as f32;
        let rtv = unsafe { self.rtv_heap.GetCPUDescriptorHandleForHeapStart() };
        let zero = [0.0f32; 4];
        unsafe {
            list.ResourceBarrier(&[transition(&geom, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_RENDER_TARGET)]);
            if full_clear {
                list.ClearRenderTargetView(rtv, &zero, None);
            }
            list.SetGraphicsRootSignature(&self.root);
            list.SetGraphicsRootConstantBufferView(0, frame_cbv);
            list.SetGraphicsRootDescriptorTable(ROOT_TABLE, heap_start);
            list.IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            list.RSSetViewports(&[D3D12_VIEWPORT { TopLeftX: 0.0, TopLeftY: 0.0, Width: size, Height: size, MinDepth: 0.0, MaxDepth: 1.0 }]);
            list.OMSetRenderTargets(1, Some(&rtv), false, None);
            list.SetPipelineState(self.geom_pso.as_ref().expect("the pipelines are taken before any liquid work"));
            for (mesh, (slot, triangles, uv_set), rect) in draws {
                let area = RECT { left: rect.x as i32, top: rect.y as i32, right: (rect.x + rect.w) as i32, bottom: (rect.y + rect.h) as i32 };
                if !full_clear {
                    list.ClearRenderTargetView(rtv, &zero, Some(&[area]));
                }
                list.RSSetScissorRects(&[area]);
                let constants = [slot, uv_set, rect.x, rect.y, rect.w, rect.h, triangles, 0];
                list.SetGraphicsRoot32BitConstants(1, 8, constants.as_ptr().cast(), 0);
                list.DrawInstanced(triangles * 3, 1, 0, 0);
                self.rastered.insert(mesh, (slot, triangles, uv_set));
            }
            list.ResourceBarrier(&[transition(&geom, D3D12_RESOURCE_STATE_RENDER_TARGET, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE)]);
        }
    }

    /// P1b: the films flow (after LiquidTileList listed the wet tiles and their neighbours): their films loaded, `substeps` x
    /// (pressure, face fluxes, limiter, update), stored back; each pass one group per flowing tile through ExecuteIndirect
    fn record_film(&mut self, list: &ID3D12GraphicsCommandList4, step: &[u32; 8], substeps: u32) {
        let Some((film_tiles, args)) = self.atlas.as_ref().map(|a| (a.film_tiles.clone(), a.args.clone())) else {
            return;
        };
        dispatch(list, &self.pso[Kernel::FilmArgs as usize], step, 1, 1);
        unsafe {
            list.ResourceBarrier(&[
                transition(&film_tiles, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE),
                transition(&args, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_COPY_DEST),
            ]);
            list.CopyBufferRegion(&args, 0, &film_tiles, 4, 12);
            list.ResourceBarrier(&[
                transition(&film_tiles, D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS),
                transition(&args, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_INDIRECT_ARGUMENT),
            ]);
        }
        let indirect = |k: Kernel, substep: u32| unsafe {
            let constants = [substep, 0, 0, 0, 0, 0, 0, 0];
            list.SetPipelineState(&self.pso[k as usize]);
            list.SetComputeRoot32BitConstants(1, 8, constants.as_ptr().cast(), 0);
            list.ExecuteIndirect(&self.dispatch, 1, &args, 0, None::<&ID3D12Resource>, 0);
            list.ResourceBarrier(&[uav_barrier()]);
        };
        indirect(Kernel::FilmLoad, 0);
        for k in 0..substeps {
            indirect(Kernel::FilmPressure, k);
            indirect(Kernel::FilmFaces, k);
            indirect(Kernel::FilmLimit, k);
            indirect(Kernel::FilmApply, k);
        }
        // films a texel cannot hold become drops: attached particles (LiquidSpawn adds them next frame)
        indirect(Kernel::FilmDropSum, substeps);
        indirect(Kernel::FilmDrops, substeps);
        indirect(Kernel::FilmStore, substeps);
        // over the uv seams (Liquid.hlsl 35b): what leaves an island goes through the deposits' table (the frame's own
        // deposits are applied by now)
        dispatch(list, &self.pso[Kernel::DepositClear as usize], step, DEPOSIT_SIZE / GROUP, 1);
        indirect(Kernel::FilmSeams, substeps);
        dispatch(list, &self.pso[Kernel::DepositApply as usize], step, DEPOSIT_SIZE / GROUP, 1);
        unsafe { list.ResourceBarrier(&[transition(&args, D3D12_RESOURCE_STATE_INDIRECT_ARGUMENT, D3D12_RESOURCE_STATE_COMMON)]) };
    }

    /// The tile map (which rectangle each 16 x 16 tile belongs to) from the CPU, through an upload buffer released later
    fn upload_tile_map(&mut self, list: &ID3D12GraphicsCommandList4) {
        let Some(tile_map) = self.atlas.as_ref().map(|a| a.tile_map.clone()) else {
            return;
        };
        self.packer.tile_map_dirty = false;
        let map = self.packer.tile_map();
        let bytes = bytes_of_slice(&map);
        let Some(upload) = self.buffer(bytes.len() as u64, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ) else {
            self.packer.tile_map_dirty = true; // again next frame
            return;
        };
        let none = D3D12_RANGE { Begin: 0, End: 0 };
        let mut mapped: *mut c_void = std::ptr::null_mut();
        if unsafe { upload.Map(0, Some(&none), Some(&mut mapped)) }.is_err() || mapped.is_null() {
            self.packer.tile_map_dirty = true;
            self.retire(Some(upload));
            return;
        }
        write(mapped.cast(), 0, bytes);
        unsafe {
            upload.Unmap(0, None);
            list.ResourceBarrier(&[transition(&tile_map, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_DEST)]);
            list.CopyBufferRegion(&tile_map, 0, &upload, 0, bytes.len() as u64);
            list.ResourceBarrier(&[transition(&tile_map, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_UNORDERED_ACCESS)]);
        }
        self.retire(Some(upload));
    }

    /// After the bridge's ray tracing passes of the frame: the atlas back to COMMON (Unity reads it through Direct3D 11)
    pub fn end_frame(&mut self, list: &ID3D12GraphicsCommandList4) {
        if !self.atlas_readable {
            return;
        }
        if let Some(a) = &self.atlas {
            unsafe {
                list.ResourceBarrier(&[transition(&a.tex12, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON)])
            };
        }
        self.atlas_readable = false;
    }

    // ---- the particle buffers

    /// A layer's buffers: made when first needed and again when its capacity changes (it starts over then)
    fn ensure_buffers(&mut self, l: usize, capacity: u32) -> bool {
        let capacity = capacity.clamp(1024, 1 << 20) / GROUP * GROUP;
        if self.layers[l].bufs.is_some() && capacity == self.layers[l].capacity {
            return true;
        }
        self.retire_layer(l);
        let n = u64::from(capacity);
        let sizes = [
            2 * n * std::mem::size_of::<ParticleGpu>() as u64, // particles: two halves
            2 * n * 16,                                       // pred
            2 * n * 16,                                       // vel
            n * 4,                                            // lambda
            n * 8,                                            // sort cell
            n * 16,                                           // keys
            (u64::from(HASH_SIZE) * 2 + 1 + u64::from(SCAN_BLOCKS)) * 4, // cells
            256,                                              // counters
            n * 16,                                           // scratch
            2 * n * 16,                                       // walls: two halves
            REQUEST_BYTES,                                    // requests
            3 * n * 80,                                       // elastic: two halves and the new values, 5 float4s a particle
        ];
        let mut made = Vec::with_capacity(sizes.len());
        for size in sizes {
            match self.uav_buffer(size) {
                Some(r) => made.push(r),
                None => {
                    for r in made {
                        self.drop_now(Some(r));
                    }
                    self.layers[l].capacity = 0;
                    return self.fail("particle buffers");
                }
            }
        }
        let mut m = made.into_iter();
        let mut next = || m.next().unwrap();
        let bufs = Some(Buffers {
            particles: next(),
            pred: next(),
            vel: next(),
            lambda: next(),
            sort_cell: next(),
            keys: next(),
            cells: next(),
            counters: next(),
            scratch: next(),
            walls: next(),
            requests: next(),
            elastic: next(),
        });
        let layer = &mut self.layers[l];
        layer.bufs = bufs;
        layer.capacity = capacity;
        layer.buffer_reset = true;
        layer.alive_seen = 0;
        log(&format!(
            "liquid: {} layer: {capacity} particles ({:.1} MB on the GPU)",
            LAYER_NAMES[l],
            (n * (2 * 64 + 2 * 16 + 2 * 16 + 4 + 8 + 16 + 16 + 2 * 16)) as f64 / 1048576.0
        ));
        true
    }

    // ---- the frame's constants and tables

    /// The liquid types and wetting profiles for a layer of spacing d (a particle's mass and its surface tension's
    /// acceleration are the layer's)
    fn fill_types(f: &mut FrameGpu, types: &[LiquidType], wetting: &[Wetting], d: f32, turbid_type: usize) {
        // P1: the films' evaporation: the clear channel's as water's (type 0), the turbid one's as the liquid the turbid channel
        // holds (the turbid type emitted last; it was the first turbid type in the table, whichever liquid the film was)
        f.atlas_time[2] = types[0].evaporation.max(0.0);
        // the turbid film: its liquid's volatile part (1 - solids) evaporates at that liquid's evaporation (um/s) and the solids
        // part of the film it leaves is residue, so the film thins at evaporation / (1 - solids) while film + residue lose the
        // evaporation; a liquid of solids only (oil) does not evaporate
        let dries = &types[turbid_type.min(types.len() - 1)];
        f.atlas_time[3] = if dries.solids < 1.0 { dries.evaporation.max(0.0) / (1.0 - dries.solids) } else { 0.0 };
        // P1b: the films' fluid: the clear channel water's (type 0), the turbid one that liquid's viscosity
        let water = &types[0];
        let turbid = &types[turbid_type.min(types.len() - 1)];
        f.film_fluid = [water.mu0.max(1e-6), turbid.mu0.max(1e-6), water.density.max(1.0), water.surface_tension.max(1e-4)];
        // the liquid type a turbid film's drops become (the clear film's: water, type 0)
        f.atlas_more[1] = turbid_type as f32;
        for (i, (g, l)) in f.types.iter_mut().zip(types).enumerate() {
            // section 59: its steady film (the attached layer's columns)
            f.film[i] = crate::film::table_cached(&crate::film::Law::of(l));
            let rho = l.density.max(1.0);
            g.a = [rho, rho * d * d * d, l.surface_tension.max(0.0), l.solids.clamp(0.0, 1.0)];
            g.b = [l.mu0.max(1e-6), l.mu_inf.max(1e-6), l.shear_time.max(0.0), l.shear_exponent.clamp(0.0, 4.0)];
            // surface tension as an acceleration on a particle: gamma / (rho d^2)
            let asks_fine = l.spacing > 0.0 && l.spacing <= FINE_SPACING_MOST;
            g.c = [if asks_fine { 1.0 } else { 0.0 }, 0.0, 0.0, g.a[2] / (rho * d * d)];
            g.d = [l.colour[0], l.colour[1], l.colour[2], if l.film > 0.5 { 1.0 } else { 0.0 }];
            let relax = if l.relaxation_time > 0.0 { 1.0 / l.relaxation_time } else { 0.0 };
            g.e = [l.yield_stress.max(0.0), l.shear_modulus.max(0.0), relax, l.breaking_stress.max(0.0)];
            g.f = [if l.coagulation_time > 0.0 { 1.0 / l.coagulation_time } else { 0.0 }, 0.0, 0.0, 0.0];
        }
        let to_rad = std::f32::consts::PI / 180.0;
        for (w, p) in wetting.iter().enumerate() {
            f.wetting[w] = [
                (p.advancing.clamp(0.0, 180.0) * to_rad).cos(),
                (p.receding.clamp(0.0, 180.0) * to_rad).cos(),
                p.capacity,
                p.sorptivity,
            ];
            f.wetting_more[w] = [p.dry_rate.max(0.0), p.porosity.clamp(0.0, 1.0), p.anisotropy.max(0.0), p.slip.max(0.0)];
        }
    }

    /// A layer's frame constants: its spacing d, substep dt and capacity
    #[allow(clippy::too_many_arguments)]
    fn fill_frame(&self, f: &mut FrameGpu, s: &Settings, input: &LqFrame, c: &Commit, frame_dt: f64, debug: bool, d: f32, dt: f32, capacity: u32) {
        let h = 2.0 * d;
        let pi = std::f64::consts::PI;
        f.gravity = [0.0, -s.gravity, 0.0, d];
        f.kernel = [h, 1.0 / h, (315.0 / (64.0 * pi * f64::from(h).powi(9))) as f32, (45.0 / (pi * f64::from(h).powi(6))) as f32];
        // the attached layer's smallest smoothing length (design sections 18, 22): h; each column's own is up to 2 h (two
        // grid cells round)
        f.layer = [h, 1.0 / h, 2.0, LAYOUT_SENTINEL];
        f.step[0] = dt;
        f.step[1] = 1.0 / dt;
        f.step[2] = capacity as f32;
        let motion = frame_dt > 1e-4 && frame_dt < 0.25;
        f.frame_time[0] = if motion { frame_dt as f32 } else { 0.0 };
        f.frame_time[1] = if motion { (1.0 / frame_dt) as f32 } else { 0.0 };
        f.frame_time[2] = c.frame as f32;
        f.solver = [s.relaxation.max(0.0), s.omega.clamp(0.05, 0.95), (32.0 / (pi * f64::from(h).powi(9))) as f32, 0.01 * h * h];
        f.center = [input.camera_pos[0], input.camera_pos[1], input.camera_pos[2], s.kill_radius.max(1.0)];
        f.collide = [s.inside_length.clamp(0.0, 0.5), s.contact_frames.clamp(0.0, 15.0), 20.0, s.kill_height];
        let (dw, dh) = match (&self.debug, debug) {
            (Some(t), true) => (t.width, t.height),
            _ => (0, 0),
        };
        f.debug = [dw as f32, dh as f32, if input.bottom_up != 0 { 1.0 } else { 0.0 }, 0.5 * d];
        f.debug_extra = [
            if input.depth_readable != 0 { 1.0 } else { 0.0 },
            input.depth_width as f32,
            input.depth_height as f32,
            if debug && dw > 0 { input.depth_width as f32 / dw as f32 } else { 2.0 },
        ];
        f.view_proj = input.view_proj;
        f.inv_gpu = input.inv_gpu_view_proj;
        let boxes = (c.boxes.len() / 6).min(MAX_BOXES);
        f.box_count[0] = boxes as f32;
        for b in 0..boxes {
            f.boxes[b * 2][..3].copy_from_slice(&c.boxes[b * 6..b * 6 + 3]);
            f.boxes[b * 2 + 1][..3].copy_from_slice(&c.boxes[b * 6 + 3..b * 6 + 6]);
        }
    }

    /// The frame's meshes for the shaders: mesh id -> (slot, a record of it), open addressing as FindMesh in Liquid.hlsl;
    /// per record: mesh id, wetting profile, solid (a closed mesh: the body), moves (a character's)
    fn fill_tables(&mut self, owners: &[LqRecordOwner]) -> (Vec<u32>, Vec<u32>) {
        let mut table = vec![0u32; MESH_TABLE_SIZE as usize * 4];
        let mut info = vec![0u32; owners.len().max(1) * 2];
        self.pass_through = false;
        let mut jumped = 0u32;
        let mut shared = state::shared();
        shared.mesh_records.clear();
        for o in owners.iter().filter(|o| o.mesh != 0) {
            *shared.mesh_records.entry(o.mesh).or_insert(0) += 1;
        }
        for (r, o) in owners.iter().enumerate() {
            if o.mesh == 0 {
                continue;
            }
            let mut profile: u32 = u32::from(o.room != 0);
            let mut flags = 0u32;
            if let Some(&mesh) = shared.mesh_flags.get(&o.mesh) {
                if (mesh & 1) != 0 {
                    flags |= 0x100;
                }
                if (mesh & 0x2000) != 0 {
                    profile = ((mesh >> 8) & 31) as u32;
                }
            }
            if o.material != 0 {
                if let Some(&m) = shared.material_profiles.get(&o.material) {
                    profile = (m as u32) & 31;
                }
            }
            if o.room == 0 {
                flags |= 0x200;
            }
            if shared.mesh_flags.get(&o.mesh).is_some_and(|&mesh| (mesh & 2) != 0) {
                flags |= 0x400; // the liquid passes through it (TraceSegment)
                self.pass_through = true;
            }
            if shared.surface_jumps.contains(&o.mesh) {
                flags |= 0x800; // (2026-11-17) its pose this frame is a jump, not motion (SurfaceVelocity)
                jumped += 1;
            }
            info[r * 2] = o.mesh as u32;
            info[r * 2 + 1] = profile | flags;
            if o.slot == NO_SLOT || (o.kind & 4) == 0 {
                continue;
            }
            let key = o.mesh as u32;
            let at = pcg(key) & (MESH_TABLE_SIZE - 1);
            for probe in 0..32u32 {
                let e = ((at + probe) & (MESH_TABLE_SIZE - 1)) as usize * 4;
                if table[e] == key {
                    break; // its first record is enough (the transform and the slot are the mesh's)
                }
                if table[e] == 0 {
                    table[e] = key;
                    table[e + 1] = o.slot;
                    table[e + 2] = r as u32;
                    // P1: its wetness rectangle (+ 1; 0 none), whose profile is the mesh's first submesh's
                    if let Some(rect) = self.packer.rects.get_mut(&o.mesh) {
                        table[e + 3] = rect.index + 1;
                        rect.profile = profile;
                    }
                    break;
                }
            }
        }
        if jumped > 0 {
            log(&format!("liquid: {jumped} records' pose this frame is a jump, not motion (their animator switched with no blend): no velocity from them"));
        }
        (table, info)
    }

    // ---- the results, a few frames late

    fn read_back(&mut self, slot: usize) {
        self.mpm.read_back(slot, self.frequency);
        if slot < SLOTS && self.slot_has_data[slot] {
            let frequency = self.frequency;
            if let Some(p) = self.profile.as_mut() {
                p.read(slot, frequency);
            }
        }
        if slot >= SLOTS || !self.slot_has_data[slot] || self.readback_data.is_null() {
            return;
        }
        self.slot_has_data[slot] = false;
        // (design section 54) the world picture drawn in this slot: its texels to the shared state, its buffers released
        if self.world.as_ref().is_some_and(|w| w.0 == slot) {
            if let Some((_, buffer, readback, width, height, records)) = self.world.take() {
                let count = (width * height) as usize;
                let none = D3D12_RANGE { Begin: 0, End: 0 };
                let mut mapped: *mut c_void = std::ptr::null_mut();
                if unsafe { readback.Map(0, None, Some(&mut mapped)) }.is_ok() && !mapped.is_null() {
                    // SAFETY: the copy into it finished (this slot's fence); it holds count texels
                    let texels = unsafe { std::slice::from_raw_parts(mapped.cast::<u32>(), count) }.to_vec();
                    unsafe { readback.Unmap(0, Some(&none)) };
                    state::shared().world_result = Some((width, height, texels, records));
                    log(&format!("liquid: the world's picture is ready ({width} x {height})"));
                }
                self.retire(Some(buffer));
                self.retire(Some(readback));
            }
        }
        // SAFETY: the readback buffer stays mapped; this slot's copy finished (the bridge waited for its fence)
        let at = unsafe { self.readback_data.add(slot * READBACK_SLOT_BYTES as usize) };
        let read_u32 = |offset: usize| unsafe { std::ptr::read_unaligned(at.add(offset).cast::<u32>()) };
        let read_u64 = |offset: usize| unsafe { std::ptr::read_unaligned(at.add(offset).cast::<u64>()) };
        // the counters: both layers' together (the most of the maxima), the fine layer's living ones also apart
        let mut sum = [0u64; counter::COUNT];
        for l in 0..LAYERS {
            if !self.layers[l].slot_ran[slot] {
                continue;
            }
            let base = l * READBACK_LAYER_BYTES as usize;
            for (i, total) in sum.iter_mut().enumerate() {
                let v = u64::from(read_u32(base + i * 4));
                let max = [counter::MAX_CELL, counter::FASTEST, counter::SURFACE_FASTEST, counter::LAND_ROOM_MESH, counter::LAND_PARTS_MESH, counter::SOLID_UNSEEN_MESH];
                *total = if max.contains(&i) { (*total).max(v) } else { *total + v };
            }
            self.layers[l].alive_seen = read_u32(base + counter::ALIVE * 4);
            // the ledger: what a full layer could not take in (its particles' volume), what died
            self.ledger.lost += f64::from(read_u32(base + counter::DROPPED * 4)) * f64::from(self.ledger.spacing[l]).powi(3);
            self.layers[l].free_seen = read_u32(base + counter::FREE_TOUCHING * 4);
            if l == LAYER_FINE {
                PUBLISHED.stat(STAT_FINE_ALIVE, self.layers[l].alive_seen.min(0x7FFF_FFFF) as i32);
            }
            // the shaders found the constants' layout other than the host writes it (LiquidFrameBegin): off for good
            let requests = base + COUNTER_BYTES as usize;
            if read_u32(requests) & 0x8000_0000 != 0 && !self.failed {
                self.fail("the shaders' constant layout does not match the host's (a stale build of Liquid.hlsl?)");
                return;
            }
            // P1: rectangles asked for (room meshes the liquid wets)
            if self.slot_atlas[slot] {
                let n = (read_u32(requests) & 0x7FFF_FFFF).min(REQUEST_BYTES as u32 / 4 - 1);
                for i in 0..n as usize {
                    let mesh = read_u32(requests + 4 + i * 4);
                    if self.requested.len() >= 256 {
                        break;
                    }
                    if mesh != 0 {
                        self.requested.insert(mesh as i32);
                    }
                }
            }
        }
        if !self.layers[LAYER_FINE].slot_ran[slot] {
            PUBLISHED.stat(STAT_FINE_ALIVE, 0);
        }
        // the fastest surface: its speed (dm/s on the GPU, mm/s published) and its record's mesh in that frame
        let surface = sum[counter::SURFACE_FASTEST];
        let record = (surface & 0x7F_FFFF) as usize;
        sum[counter::SURFACE_FASTEST] = (surface >> 23) * 100;
        PUBLISHED.stat(state::STAT_SURFACE_MESH, if surface == 0 { 0 } else { self.slot_meshes[slot].get(record).copied().unwrap_or(0) });
        for (i, total) in sum.iter().enumerate() {
            // the example meshes are renderer ids: their bits as they are (negative ids too)
            let id = i == counter::LAND_ROOM_MESH || i == counter::LAND_PARTS_MESH || i == counter::SOLID_UNSEEN_MESH;
            PUBLISHED.stat(i, if id { *total as u32 as i32 } else { (*total).min(0x7FFF_FFFF) as i32 });
        }
        let nl = |i: usize| sum[i] as f64 * 1e-12;
        self.ledger.particles = nl(counter::VOLUME_NL);
        self.ledger.lost += nl(counter::DIED_NL);
        if self.slot_atlas_update[slot] {
            self.ledger.film = nl(counter::FILM_NL);
            self.ledger.soaked = nl(counter::SOAKED_NL);
            self.ledger.residue = nl(counter::RESIDUE_NL);
            self.ledger.evaporated += nl(counter::EVAPORATED_NL);
        }
        self.ledger.publish();
        if self.slot_left[slot] {
            self.ampm_left = std::array::from_fn(|i| read_u32(READBACK_LEFT_AT as usize + i * 4));
        }
        // (2026-12-14: a film gathered into drops goes to the network) the drops the films made that frame:
        // the neural engine's (each its particle's volume, AtlasMore.z)
        if std::mem::take(&mut self.slot_drops[slot]) {
            if let Some((rt, volume)) = self.ampm_rt.as_ref().and_then(|rt| rt.neural_volume().map(|v| (rt, v))) {
                let n = read_u32(READBACK_DROPS_AT as usize).min(FILM_MAX_SPAWNS) as usize;
                let drops: Vec<[f32; 4]> = (0..n)
                    .map(|k| {
                        let at = READBACK_DROPS_AT as usize + 16 + k * 64;
                        [f32::from_bits(read_u32(at)), f32::from_bits(read_u32(at + 4)), f32::from_bits(read_u32(at + 8)), volume]
                    })
                    .filter(|d| d.iter().all(|v| v.is_finite()))
                    .collect();
                if !drops.is_empty() {
                    rt.hand_drops(&drops);
                }
            }
        }
        // (diagnostics, 2026-11-17, LIQUID_AMPM_MOTION_PROBE=1: the solid surface speed's spikes as the thrusting starts) a brick
        // build that gave AMPM a surface over 1.5 m/s: its speed, whose, how many points, the frame's step and game time
        let (built, step_dt, at) = self.slot_bricks[slot];
        // (diagnostics, LIQUID_AMPM_MOTION_PROBE=1) the record that moved most since the frame before, every frame it moved
        // over 0.5 m/s: its largest and mean displacement, its mesh, the records over 5 cm, the frame's step and game time
        if self.slot_left[slot] && motion_probe_on() {
            let probe = read_u32(READBACK_LEFT_AT as usize + 36);
            let moved = read_u32(READBACK_LEFT_AT as usize + 40);
            let most = f64::from(probe >> 20) * 1e-3;
            let mean = f64::from((probe >> 10) & 1023) * 1e-3;
            let record = (probe & 1023) as usize;
            if step_dt > 0.0 && most / step_dt > 0.5 {
                let mesh = self.slot_meshes[slot].get(record).copied().unwrap_or(0);
                log(&format!(
                    "liquid: AMPM motion probe: game time {:.3} s, step {:.1} ms: record {} (mesh {}) moved at most {:.3} m ({:.2} m/s), {:.3} m on average; {} records over 5 cm",
                    at,
                    step_dt * 1000.0,
                    record,
                    mesh,
                    most,
                    most / step_dt,
                    mean,
                    moved
                ));
                // its name in the plugin's status line ("fastest surface under a column ... (name of whom)"): published in place
                // of the columns' fastest surface while the probe is on
                PUBLISHED.stat(counter::SURFACE_FASTEST, (most / step_dt * 1000.0) as i32);
                PUBLISHED.stat(state::STAT_SURFACE_MESH, mesh);
            }
        }
        if built {
            let fastest = read_u32(READBACK_LEFT_AT as usize + 28);
            let fast = read_u32(READBACK_LEFT_AT as usize + 32);
            let speed = f64::from(fastest >> 20) * 0.01;
            if speed > 1.5 && motion_probe_on() {
                let record = (fastest & 0xFFFFF) as usize;
                let mesh = self.slot_meshes[slot].get(record).copied().unwrap_or(0);
                log(&format!(
                    "liquid: AMPM bricks (diagnostics): a surface at {:.2} m/s ({:.3} m in the frame's {:.1} ms; record {}, mesh {}), {} points over 1.5 m/s, at game time {:.3} s",
                    speed,
                    speed * step_dt,
                    step_dt * 1000.0,
                    record,
                    mesh,
                    fast,
                    at
                ));
            }
        }
        if self.slot_atlas[slot] {
            self.wet_tiles = read_u32(READBACK_FILM_AT as usize);
            self.drops_waiting = read_u32(READBACK_FILM_AT as usize + 4);
        }
        if self.frequency == 0 {
            return;
        }
        let stamps = READBACK_STAMPS_AT as usize;
        let t = |i: u32| read_u64(stamps + i as usize * 8);
        let to_ms = 1000.0 / self.frequency as f64;
        let span = |a: u32, b: u32| if t(b) >= t(a) { (t(b) - t(a)) as f64 * to_ms } else { 0.0 };
        let steps = self.layers[LAYER_COARSE].slot_steps[slot];
        let (mut sort, mut solve, mut collide, mut viscosity) = (0.0, 0.0, 0.0, 0.0);
        let mut previous = 1;
        for k in 0..steps {
            sort += span(previous, 2 + k * 4);
            solve += span(2 + k * 4, 3 + k * 4);
            collide += span(3 + k * 4, 4 + k * 4);
            viscosity += span(4 + k * 4, 5 + k * 4);
            previous = 5 + k * 4;
        }
        let fine_ran = self.layers[LAYER_FINE].slot_ran[slot];
        PUBLISHED.set_ms(0, span(0, STAMPS_PER_FRAME - 1));
        PUBLISHED.set_ms(1, span(0, 1));
        PUBLISHED.set_ms(2, sort);
        PUBLISHED.set_ms(3, solve);
        PUBLISHED.set_ms(4, collide);
        PUBLISHED.set_ms(5, viscosity);
        let atlas_from = if fine_ran { STAMP_FINE + 1 } else { previous };
        PUBLISHED.set_ms(7, if self.slot_atlas[slot] { span(atlas_from, STAMP_ATLAS) } else { 0.0 });
        PUBLISHED.set_ms(6, if self.slot_debug[slot] { span(STAMP_ATLAS, STAMPS_PER_FRAME - 1) } else { 0.0 });
        PUBLISHED.set_ms(MS_FINE, if fine_ran { span(STAMP_FINE, STAMP_FINE + 1) } else { 0.0 });
        // the fine layer's stages
        let (mut sort, mut solve, mut collide, mut rest) = (0.0, 0.0, 0.0, 0.0);
        if fine_ran {
            let base = STAMP_FINE_STAGES;
            let mut previous = base + 1;
            for k in 0..self.layers[LAYER_FINE].slot_steps[slot].min(MAX_SUBSTEPS) {
                sort += span(previous, base + 2 + k * 4);
                solve += span(base + 2 + k * 4, base + 3 + k * 4);
                collide += span(base + 3 + k * 4, base + 4 + k * 4);
                rest += span(base + 4 + k * 4, base + 5 + k * 4);
                previous = base + 5 + k * 4;
            }
        }
        PUBLISHED.set_ms(MS_FINE + 1, sort);
        PUBLISHED.set_ms(MS_FINE + 2, solve);
        PUBLISHED.set_ms(MS_FINE + 3, collide);
        PUBLISHED.set_ms(MS_FINE + 4, rest);
    }

    /// The root UAVs of a layer: its buffers, and the shared ones (the counters of the coarse layer stand in for buffers
    /// that do not exist now: never read then)
    fn layer_uavs(&self, b: &Buffers, stand: &ID3D12Resource) -> [u64; ROOT_UAVS as usize] {
        let stand_in = |r: Option<&ID3D12Resource>| unsafe { r.unwrap_or(stand).GetGPUVirtualAddress() };
        let uavs = unsafe {
            [
                b.particles.GetGPUVirtualAddress(),
                b.pred.GetGPUVirtualAddress(),
                b.vel.GetGPUVirtualAddress(),
                b.lambda.GetGPUVirtualAddress(),
                b.sort_cell.GetGPUVirtualAddress(),
                b.keys.GetGPUVirtualAddress(),
                b.cells.GetGPUVirtualAddress(),
                b.counters.GetGPUVirtualAddress(),
                b.scratch.GetGPUVirtualAddress(),
                stand_in(self.debug.as_ref().map(|d| &d.depth)),
                stand_in(self.atlas.as_ref().map(|a| &a.deposits)),
                stand_in(self.atlas.as_ref().map(|a| &a.tile_map)),
                b.requests.GetGPUVirtualAddress(),
                b.walls.GetGPUVirtualAddress(),
                stand_in(self.atlas.as_ref().map(|a| &a.film_tiles)), // P1b
                stand_in(self.atlas.as_ref().map(|a| &a.film)),
                b.elastic.GetGPUVirtualAddress(), // u16: section 62
                stand_in(self.mpm.buffer.as_ref()), // u17: section 75
            ]
        };
        const _: () = assert!(ROOT_UAVS == 18);
        uavs
    }

    /// One layer's frame (bound with bind_layer): its frame start, then its substeps (emit; on the coarse layer's first the
    /// drops the films made; predict, sort, the walls, the constraint iterations, collisions, density and forces, the
    /// implicit viscosity, apply). `stamps`: the slot's first query when timed substep by substep. Its half afterwards.
    #[allow(clippy::too_many_arguments)]
    fn record_layer(
        &self,
        list: &ID3D12GraphicsCommandList4,
        bind: &LayerBind,
        layer: usize,
        steps: u32,
        emission: &Emission,
        iterations: u32,
        viscosity_iterations: u32,
        viscous: bool,
        base: [u32; 8],
        spawn: bool,
        boundary: bool,
        stamps: Option<u32>,
    ) -> u32 {
        let stamp = |index: u32| {
            if let Some(first) = stamps {
                unsafe { list.EndQuery(&self.timestamps, D3D12_QUERY_TYPE_TIMESTAMP, first + index) };
            }
        };
        let pso = &self.pso;
        let profile = self.profile.as_ref();
        let run = |k: Kernel, groups: u32, step: &[u32; 8]| unsafe {
            let timed = profile.and_then(|p| p.begin(list, layer, k).map(|at| (p, at)));
            list.SetPipelineState(&pso[k as usize]);
            list.SetComputeRoot32BitConstants(1, 8, step.as_ptr().cast(), 0);
            list.Dispatch(groups.max(1), 1, 1);
            list.ResourceBarrier(&[uav_barrier()]);
            if let Some((p, at)) = timed {
                list.EndQuery(&p.heap, D3D12_QUERY_TYPE_TIMESTAMP, at + 1);
            }
        };
        let mut half = bind.half;
        let mut step = base;
        step[3] = half;
        run(Kernel::FrameBegin, 1, &step);
        run(Kernel::FrameStart, bind.groups, &step);
        stamp(1);
        for k in 0..steps.min(MAX_SUBSTEPS) {
            let ku = k as usize;
            step[0] = k;
            step[1] = emission.total[ku];
            step[2] = emission.count[ku];
            step[3] = half;
            step[4] = 0;
            step[5] = u32::from(k + 1 == steps);
            step[6] = base[6].wrapping_mul(MAX_SUBSTEPS).wrapping_add(k).wrapping_add((layer as u32) << 30);
            unsafe {
                list.SetComputeRootShaderResourceView(6, bind.emitters + u64::from(k) * MAX_EMITTERS as u64 * std::mem::size_of::<EmitterGpu>() as u64)
            };
            run(Kernel::ClearCells, HASH_SIZE / GROUP, &step);
            if emission.total[ku] > 0 {
                run(Kernel::Emit, emission.total[ku].div_ceil(GROUP), &step);
            }
            if k == 0 && spawn {
                // P1b: drops the films made at the last atlas update
                run(Kernel::Spawn, FILM_MAX_SPAWNS.div_ceil(GROUP), &step);
                run(Kernel::SpawnDone, 1, &step);
            }
            run(Kernel::Predict, bind.groups, &step);
            run(Kernel::ScanBlocks, SCAN_BLOCKS, &step);
            run(Kernel::ScanSums, 1, &step);
            run(Kernel::ScanAdd, HASH_SIZE / GROUP, &step);
            run(Kernel::Scatter, bind.groups, &step);
            if boundary {
                run(Kernel::Walls, bind.groups, &step); // the surfaces next to each particle, for the solve
            }
            stamp(2 + k * 4);
            let mut parity = 0u32;
            for _ in 0..iterations.max(2) {
                step[4] = parity;
                run(Kernel::Lambda, bind.team_groups, &step);
                run(Kernel::Delta, bind.team_groups, &step);
                parity ^= 1;
            }
            stamp(3 + k * 4);
            step[4] = parity;
            run(Kernel::Finish, bind.groups, &step);
            stamp(4 + k * 4);
            step[4] = 0;
            run(Kernel::Density, bind.team_groups, &step);
            run(Kernel::Forces, bind.team_groups, &step);
            run(Kernel::SurfaceTension, bind.team_groups, &step); // the surface tension (section 64)
            run(Kernel::LayerCurvature, bind.team_groups, &step); // the attached layer's capillary pressure
            run(Kernel::Layer, bind.team_groups, &step); // its forces (for the next prediction)
            // the viscosity every substep, its passes (design section 40: at 240 Hz, three substeps in four left a gel
            // without its viscosity under the cohesion and the density constraint, and its drops came apart)
            let mut vel_parity = 0u32;
            let passes = viscosity_iterations.min(32);
            if viscous {
                for _ in 0..passes {
                    step[4] = vel_parity | (passes << 8);
                    run(Kernel::Viscosity, bind.team_groups, &step);
                    vel_parity ^= 1;
                }
            }
            step[4] = vel_parity;
            run(Kernel::Apply, bind.groups, &step);
            stamp(5 + k * 4);
            half ^= 1;
        }
        half
    }

    // ---- one frame

    /// One frame (RTBridge.cpp RunFrame, after the top level, before the ray tracing passes)
    pub fn record(&mut self, input: &LqFrame, list: &ID3D12GraphicsCommandList4, heap: &ID3D12DescriptorHeap) {
        use std::sync::atomic::Ordering::Relaxed;
        self.records += 1;
        self.release_retired();
        let slot = (input.slot as usize).min(SLOTS - 1);
        self.read_back(slot);
        if let Some(p) = self.profile.as_ref() {
            p.slot.set(slot);
        }
        let (mut s, commit, clear, surface_waiting, mut types, wetting, lights, light_count, reset) = {
            let mut shared = state::shared();
            let mut commit = None;
            if input.camera != 0 && input.frame >= 0 {
                let c = &shared.commits[(input.frame as u32 % 16) as usize];
                if c.frame == input.frame {
                    commit = Some(c.clone());
                }
            }
            (
                shared.settings,
                commit,
                shared.clear_requested,
                !shared.surface_requests.is_empty(),
                shared.types,
                shared.wetting,
                shared.lights,
                shared.light_count,
                std::mem::take(&mut shared.reset_requested),
            )
        };
        if reset {
            self.reset_all();
        }
        apply_tier(&mut s);
        if !s.enabled || self.failed {
            // off: every resource goes (the rule: a feature turned off frees its memory)
            self.last_time_known = false;
            self.release_all(if s.enabled { "failed" } else { "turned off" });
            self.ampm_rt = None;
            return;
        }
        // (section 85) AMPM's worker started or stopped with the setting; the bridge's fence at the frame's start
        if s.ampm && self.ampm_rt.is_none() && !self.ampm_failed {
            // (diagnostics) the leak height for the engine it makes (ampm.rs reads LIQUID_AMPM_LEAK_Y)
            if s.ampm_leak_y != 0.0 {
                std::env::set_var("LIQUID_AMPM_LEAK_Y", s.ampm_leak_y.to_string());
            }
            self.ampm_rt = crate::ampm_rt::AmpmRuntime::start(&self.dev12);
            self.ampm_failed = self.ampm_rt.is_none();
        }
        if self.ampm_rt.as_ref().is_some_and(|r| r.failed()) {
            self.ampm_rt = None;
            self.ampm_failed = true;
            log("liquid: AMPM is off until the game restarts (see the line above); the gels go back to the particle layers");
        }
        if !s.ampm && self.ampm_rt.is_some() {
            self.ampm_rt = None;
            log("liquid: AMPM stopped (turned off): its memory goes");
        }
        // while AMPM runs, the liquids with an elastic network (a pack's gels: semen's coagulum) are its: its material is a
        // gel's (Hencky / Gent elements with yield and damage). What the pack says, not a liquid's name: another pack's gel
        // goes the same way. Off (or failed), they stay in the particle layers
        if self.ampm_rt.is_some() {
            for t in types.iter_mut().filter(|t| t.shear_modulus > 0.0) {
                t.mpm = true;
            }
        }
        if let (Some(rt), Some(q)) = (self.ampm_rt.as_mut(), self.queue.as_ref()) {
            rt.frame_begin(q);
        }
        let Some(commit) = commit else {
            self.last_time_known = false; // the poses between frames we do not see are not this frame's last
            return;
        };
        let h = 1.0 / f64::from(s.substep_hz).max(30.0);
        let frame_dt = if self.last_time_known { commit.time - self.last_time } else { 0.0 };
        self.last_time = commit.time;
        self.last_time_known = true;
        if !self.sim_time_known || commit.time < self.sim_time - 1.0 {
            self.sim_time = commit.time; // the first frame, or the clock went back (a new game)
            self.sim_time_known = true;
        }
        let (steps, sim_time) = substeps(self.sim_time, commit.time, h, s.max_substeps);
        self.sim_time = sim_time;
        self.sim_elapsed += f64::from(steps) * h;
        PUBLISHED.stat(state::STAT_SIM_TICKS, ((self.sim_elapsed * 1e4) as i64 & 0x7FFF_FFFF) as i32);
        // the layers (section 16): the fine one runs ceil(sqrt(d / d_fine)) substeps per coarse one, so that gravity presses
        // it as far per substep, for its spacing, as the coarse one at 480 Hz (960 Hz at 1.5 mm)
        let limit = TIER_LIMITS[s.tier.min(2) as usize];
        let spacing = [s.spacing, s.fine_spacing];
        let mut emitters: [Vec<EmitterInput>; LAYERS] = [Vec::new(), Vec::new()];
        // (section 75) the liquids the MPM solver moves: theirs alone
        let mut mpm_emitters: Vec<EmitterInput> = Vec::new();
        for e in &commit.emitters {
            if types[e.kind.clamp(0, MAX_TYPES as i32 - 1) as usize].mpm {
                mpm_emitters.push(*e);
                continue;
            }
            // the spacing the emitter asks for, else its liquid type's
            let asked = if e.spacing > 0.0 { e.spacing } else { types[e.kind.clamp(0, MAX_TYPES as i32 - 1) as usize].spacing };
            // a stream thinner than the coarse spacing (its diameter 2 sqrt(rate / (pi speed))) is no stream of coarse particles:
            // it flies in the fine layer, and what lands goes to the coarse one (LiquidHandover; with the wetness atlas, whose
            // queue carries it)
            let stream = if e.speed > 0.01 && e.rate > 0.0 { 2.0 * (e.rate / (std::f32::consts::PI * e.speed)).sqrt() } else { f32::INFINITY };
            let thin = stream < s.spacing && s.fine_capacity > 0 && s.wetness;
            emitters[if (asked > 0.0 && asked <= FINE_SPACING_MOST) || thin { LAYER_FINE } else { LAYER_COARSE }].push(*e);
        }
        let emitting = [emitters[0].iter().any(|e| e.rate > 0.0), emitters[1].iter().any(|e| e.rate > 0.0)];
        // (section 85) AMPM on: the MPM liquids' emitters go to its worker (the MPM solver stays idle); it keeps the frame
        // running while it has liquid
        let mut ampm_live = false;
        if let Some(rt) = self.ampm_rt.as_ref() {
            rt.submit(commit.time, frame_dt, &mpm_emitters, &types, s.kill_height, s.gravity, clear, std::mem::take(&mut self.ampm_reset));
            let pouring = mpm_emitters.iter().any(|e| e.rate > 0.0);
            ampm_live = rt.particles() > 0 || pouring;
            mpm_emitters.clear();
            self.ampm_frames += 1;
            // the log: every 30 frames for 20 s after a pour (the bot's bursts read it), then every 300
            self.ampm_quiet = if pouring { 0 } else { self.ampm_quiet.saturating_add(1) };
            let every = if self.ampm_quiet < 1200 { 30 } else { 300 };
            if self.ampm_frames % every == 0 && ampm_live {
                let st = rt.stats();
                // the chunk's game time over its GPU time: the real-time factor (1 and more: it keeps up)
                let factor = if st.chunk_ms > 0.0 { f64::from(st.substeps) * f64::from(st.dt) / (st.chunk_ms * 1e-3) } else { 0.0 };
                // (2026-11-17, diagnostics) the finish on light true nodes: the solve's x and the residual over the mass
                log(&format!(
                    "liquid: AMPM light nodes (1 - 5 % of a full one): {} node-steps, the solve's |x| on them at most {:.3} m/s, |v - x| (the finish's residual over the mass) at most {:.3} m/s; on heavier nodes |v - x| at most {:.3} m/s; the slaves' gradient terms {} kept, {} dropped (a neighbour's mass)",
                    st.light[0] as u64,
                    st.light[1],
                    st.light[2],
                    st.light[3],
                    st.slave_grad[0],
                    st.slave_grad[1]
                ));
                // (2026-11-17) the box and the liquid past it, a line of its own just before the summary (the bridge's log
                // lines end at some 1000 characters: the summary's tail was cut; semen_test.py reads both)
                log(&format!(
                    "liquid: AMPM poured {:.3} mL by the game's clock ({:.3} mL of it owed, {:.3} mL laid outside the box, {:.3} mL found the particle store full); past its box: moved {} times, {:.3} mL lost past its faces ({:.3} mL of it flung, 0.5 m/s and more), {:.3} mL handed on as film ({:.3} mL of it off a surface, to where it falls; {:.3} mL laid, {:.3} mL found no surface, {} overwritten, {} waiting for a rectangle); the atlas holds {:.3} mL of film, {:.3} mL soaked, {:.3} mL residue; the layers' particles {:.3} mL (a film past a puddle's height makes drops)",
                    st.poured_ml,
                    st.owed_ml,
                    st.outside_ml,
                    st.full_ml,
                    st.box_moves,
                    st.gone_ml,
                    st.gone_why_ml[0],
                    st.film_ml,
                    st.gone_why_ml[1],
                    f64::from(self.ampm_left[0]) * 1e-6,
                    f64::from(self.ampm_left[1]) * 1e-6,
                    self.ampm_left[2],
                    self.ampm_left[3],
                    self.ledger.film * 1e6,
                    self.ledger.soaked * 1e6,
                    self.ledger.residue * 1e6,
                    self.ledger.particles * 1e6
                ));
                log(&format!(
                    "liquid: AMPM {} particles ({:.3} mL, lowest at {:.3} m), {} blocks, {} substeps of {:.0} us a chunk ({:.1} ms GPU, {:.2}x real time), \
                     fastest {:.2} m/s, {:.3} s behind, simulated {:.2} s, {} gone, {} relayout round trips, {} tiles asking for bricks, bricks taken {} times; {} of {} frames drew it, {} brick builds{}",
                    st.particles,
                    st.volume * 1e6,
                    st.lowest,
                    st.blocks,
                    st.substeps,
                    st.dt * 1e6,
                    st.chunk_ms,
                    factor,
                    st.vmax,
                    st.behind,
                    st.sim_time,
                    st.killed,
                    st.relayout_trips,
                    st.requests,
                    st.bricks_taken,
                    st.frames_drawn,
                    st.frames,
                    st.bricks_built,
                    format!(
                        "{}{}",
                        if st.pool_overflow > 0 { ", block pool full" } else { "" },
                        // past the list: the farthest rings of the dilation went without bricks
                        if st.requests > crate::ampm_rt::MAX_REQUESTS { format!(", {} past the requests' room", st.requests - crate::ampm_rt::MAX_REQUESTS) } else { String::new() }
                    ) + &if st.held > 0 { format!(", {} particle steps held for want of solid data", st.held) } else { String::new() }
                        + &if st.pushed > 0 { format!(", pushed out of solids {} steps ({} squeezed; longest run {}, {} particles past 16 in a row)", st.pushed, st.squeezed, st.push_run, st.push_long) } else { String::new() }
                        + &format!(", solid data {:.0} ms old at the chunk (moved on by its velocity)", st.solid_lag * 1000.0)
                        + &format!(", fastest solid surface {:.2} m/s{}", st.wall_speed, if st.wall_fast_chunk > 0 { format!(" (over 3 m/s first at chunk {})", st.wall_fast_chunk) } else { String::new() })
                        + &format!(", sparse nodes (under 1 % of a full one) {} node-steps, the solve's |x| on them at most {:.2} m/s, |v| after {:.2} m/s, slaves {} node-steps ({} isolated left their own)", st.sparse_nodes, st.sparse_x, st.sparse_v, st.slaves, st.slaves_left)
                ));
            }
        }
        // (section 62) the networks in each layer: a layer emptied forgets them
        for l in 0..LAYERS {
            if self.layers[l].alive_seen == 0 && !emitting[l] {
                self.layers[l].elastic_types = 0;
            }
            for e in emitters[l].iter().filter(|e| e.rate > 0.0 && e.kind >= 0 && (e.kind as usize) < MAX_TYPES) {
                if types[e.kind as usize].shear_modulus > 0.0 {
                    self.layers[l].elastic_types |= 1 << e.kind;
                }
            }
        }
        // that rate is for its free particles, the 3D solve's (a heap of them pressed by gravity). A layer lying on the surfaces
        // has none in it, and the coarse rate holds it: its capillary waves at the fine resolution, (pi / h) sqrt(gamma H / rho),
        // cross a smoothing length in 6 ms (the 480 Hz step 0.35 of it), and a free 1.5 mm drop's surface tension asks for
        // under 2.7 ms (sqrt(rho d^3 / (2 pi gamma))). So the fine layer runs at the coarse rate while none of its free particles
        // has free ones round it (as last read back: a drop falling alone presses on nothing, one just off a layer's edge on its
        // columns as on a wall; a stream, a heap, a splash does) and nothing is emitted into it: a resting layer half its
        // substeps (design section 37; with "any free particle", the few drops falling off a bikini's edge held a third of the
        // game's frames at 960 Hz, with "any neighbour" a drop just off the edge still a sixth)
        let free_ratio = (f64::from(s.spacing) / f64::from(s.fine_spacing)).sqrt().ceil().clamp(1.0, 4.0) as u32;
        let ratio = if emitting[LAYER_FINE] || self.layers[LAYER_FINE].free_seen > 0 { free_ratio } else { 1 };
        let mut h_layer = [h, h / f64::from(ratio)];
        // (section 62) an elastic network's waves: its free particles' stress is stepped explicitly, stable while a substep is
        // under some 0.2 of the time its fastest wave takes to cross a particle spacing (measured: a 200 Pa gel's drop flew apart
        // at 0.31 and stayed whole at 0.20; a 1000 Pa one apart at 0.26). The wave speed with the stress it can hold,
        // sqrt((G + breaking) / rho) (a network that never breaks: G alone); a layer with free particles of such a liquid runs as
        // many more substeps as it needs for 0.15 (the 1 minute coagulum's, 0.06 m/s at 1.5 mm, asks 3.6 ms: none)
        // (section 64) and the surface tension's capillary waves, stepped explicitly too: stable while a substep is under
        // 0.25 sqrt(rho h^3 / (2 pi gamma)) (Morris 2000; Brackbill et al. 1992's criterion at the smoothing length): water's
        // 1.9 ms at 1.5 mm, 1.05 ms at 1 mm, under the layers' own substeps at the spacings the game uses; a finer spacing's
        // liquid runs as many more as it needs (any liquid's: the most demanding of them)
        let mut more = [1u32; LAYERS];
        for l in 0..LAYERS {
            let free = l == LAYER_COARSE || emitting[LAYER_FINE] || self.layers[LAYER_FINE].free_seen > 0;
            if !free {
                continue;
            }
            let mut most = f64::INFINITY;
            let mask = self.layers[l].elastic_types;
            let mut fastest = 0.0f64;
            for (_, t) in types.iter().enumerate().filter(|(k, _)| mask & (1 << k) != 0) {
                let wave = ((f64::from(t.shear_modulus) + f64::from(t.breaking_stress)) / f64::from(t.density.max(1.0))).sqrt();
                fastest = fastest.max(wave);
            }
            if fastest > 0.0 {
                most = most.min(0.15 * f64::from(spacing[l]) / fastest);
            }
            let kernel = 2.0 * f64::from(spacing[l]);
            for t in types.iter().filter(|t| t.surface_tension > 0.0 && t.density > 0.0) {
                let capillary = 0.25 * (f64::from(t.density) * kernel.powi(3) / (2.0 * std::f64::consts::PI * f64::from(t.surface_tension))).sqrt();
                most = most.min(capillary);
            }
            if h_layer[l] > most {
                more[l] = ((h_layer[l] / most).ceil() as u32).clamp(1, 8);
                h_layer[l] /= f64::from(more[l]);
            }
        }
        // a turbid film's drops become the first turbid type's particles, in its layer
        // the turbid film's liquid: the turbid type emitted last (the atlas has one turbid channel; the first turbid type in
        // the packs was milk, so a fine liquid's films made 5 mm milk particles); until one is emitted, the first turbid type
        for e in commit.emitters.iter().filter(|e| e.rate > 0.0 && e.kind >= 0 && (e.kind as usize) < MAX_TYPES) {
            if types[e.kind as usize].film > 0.5 {
                self.turbid_type = Some(e.kind as usize);
            }
        }
        let turbid_type = self.turbid_type.unwrap_or_else(|| types.iter().position(|t| t.film > 0.5).unwrap_or(0));
        PUBLISHED.stat(STAT_TURBID, turbid_type as i32);
        let fine_drops = types[turbid_type].film > 0.5 && types[turbid_type].spacing > 0.0 && types[turbid_type].spacing <= FINE_SPACING_MOST;
        // (2026-12-15, a live test: with the liquid simulation on it stuttered now and then, liquid or no liquid)
        // A clear asked for with nothing held - no particle buffers, no atlas, no MPM buffer - made both layers busy: all the
        // liquid's memory made (some 450 MB, a frame of 300 - 640 ms), nothing to do in it for 600 frames, the memory given
        // back - and giving it back asks for a clear "for a fresh start when it comes back": the same again, every ten
        // seconds for as long as the simulation was on (2 - 5 frames over 33 ms in each 10 s of a Free H without liquid;
        // none with it off). With nothing held there is nothing to clear: the request is met here, the liquid stays idle
        let clear = if clear && self.layers.iter().all(|l| l.bufs.is_none()) && self.atlas.is_none() && self.mpm.buffer.is_none() {
            self.mpm.clear();
            state::shared().clear_requested = false;
            for layer in self.layers.iter_mut() {
                layer.current_half = 0;
                layer.accumulators.clear();
            }
            self.ledger.emitted = self.ledger.film + self.ledger.soaked + self.ledger.residue;
            self.ledger.particles = 0.0;
            self.ledger.evaporated = 0.0;
            self.ledger.lost = 0.0;
            self.last_emitter_pos.clear();
            for i in 0..counter::COUNT {
                PUBLISHED.stat(i, 0);
            }
            false
        } else {
            clear
        };
        let drops = self.atlas.is_some() && self.drops_waiting > 0;
        let busy = [
            emitting[LAYER_COARSE] || clear || surface_waiting || drops,
            emitting[LAYER_FINE] || clear || (drops && fine_drops),
        ];
        // a layer with nothing alive (as last read back, a few frames late) and nothing coming skips its particles' work;
        // while the atlas still has films (they flow, evaporate, soak in) only the atlas runs, otherwise no GPU work at all
        let mut idle = [false; LAYERS];
        for (l, layer) in self.layers.iter_mut().enumerate() {
            if busy[l] || layer.alive_seen > 0 {
                layer.quiet_frames = 0;
            } else {
                layer.quiet_frames = layer.quiet_frames.saturating_add(1);
            }
            // (a layer without buffers has nothing alive to wait for: idle at once - the first frames after the simulation
            // is turned on made all its memory for nothing)
            idle[l] = !busy[l] && (layer.quiet_frames > SLOTS as u32 + 2 || layer.bufs.is_none());
        }
        let wet = s.wetness && self.atlas.is_some() && self.wet_tiles > 0;
        // why the liquid runs this frame, for the statistics line (bits: 1, 2 the coarse / fine layer's emitters; 4 a clear;
        // 8 surface deposits waiting; 16 drops from films waiting; 32, 64 coarse / fine particles alive; 128 films in the
        // atlas; 256 debug points)
        let reasons = u32::from(emitting[LAYER_COARSE])
            | u32::from(emitting[LAYER_FINE]) << 1
            | u32::from(clear) << 2
            | u32::from(surface_waiting) << 3
            | u32::from(drops) << 4
            | u32::from(self.layers[LAYER_COARSE].alive_seen > 0) << 5
            | u32::from(self.layers[LAYER_FINE].alive_seen > 0) << 6
            | u32::from(wet) << 7
            | u32::from(s.debug && self.debug_shown) << 8;
        PUBLISHED.stat(STAT_BUSY, reasons as i32);
        let mpm_busy = self.mpm.busy(&mpm_emitters);
        if idle.iter().all(|&i| i) && !wet && !(s.debug && self.debug_shown) && !mpm_busy && !ampm_live {
            PUBLISHED.stat(counter::COUNT + 2, 0);
            // no liquid for a while (some 10 s): its memory goes too; the next emitter makes it again
            if self.layers.iter().all(|l| l.quiet_frames > 600) && self.layers.iter().any(|l| l.bufs.is_some()) {
                if self.atlas.is_some() && self.ledger.residue + self.ledger.soaked > 1e-12 {
                    self.release_but_atlas("no liquid for a while");
                } else {
                    self.release_all("no liquid for a while");
                }
            }
            return;
        }
        // (section 84) the first frame with work: the pipelines from their thread
        if !self.pipelines_ready() {
            return;
        }
        // the fine layer alone gives its particle memory back after some 10 s without liquid
        if idle[LAYER_FINE] && self.layers[LAYER_FINE].quiet_frames > 600 && self.layers[LAYER_FINE].bufs.is_some() {
            self.retire_layer(LAYER_FINE);
            log("liquid: the fine layer's particles released (none for a while)");
        }
        // the coarse layer's buffers whenever anything runs (its counters, the films' drops and the atlas' bindings are
        // there); the fine layer's while it has liquid
        let run = [true, !idle[LAYER_FINE]];
        if !self.ensure_buffers(LAYER_COARSE, s.capacity) {
            return;
        }
        if run[LAYER_FINE] && !self.ensure_buffers(LAYER_FINE, s.fine_capacity.min(limit.fine_capacity)) {
            return;
        }
        let layer_steps = [
            if idle[LAYER_COARSE] { 0 } else { (steps * more[LAYER_COARSE]).min(MAX_SUBSTEPS) },
            if run[LAYER_FINE] { (steps * ratio * more[LAYER_FINE]).min(limit.fine_substeps).min(MAX_SUBSTEPS) } else { 0 },
        ];
        let mut clear_layer = [clear; LAYERS];
        for (l, layer) in self.layers.iter_mut().enumerate() {
            if layer.buffer_reset {
                clear_layer[l] = true; // new buffers hold nothing yet
                layer.buffer_reset = false;
            }
            if clear_layer[l] {
                layer.current_half = 0;
                layer.accumulators.clear();
            }
        }
        if clear {
            self.mpm.clear();
            state::shared().clear_requested = false;
            // the ledger starts anew with the particles gone; the films stay (the atlas is not cleared): as if let out before
            self.ledger.emitted = self.ledger.film + self.ledger.soaked + self.ledger.residue;
            self.ledger.particles = 0.0;
            self.ledger.evaporated = 0.0;
            self.ledger.lost = 0.0;
            // the last scene's frame statistics (its fastest particle) gone with it: an idle liquid publishes none anew, and
            // the next scene's first statistics line said the old scene's
            for i in 0..counter::COUNT {
                PUBLISHED.stat(i, 0);
            }
        }
        // P1: the wetness atlas (made with the first rectangle a mesh needs; its size and format by the tier)
        let atlas = s.wetness && self.ensure_atlas(s.tier.min(2));
        if !s.wetness && self.atlas.is_some() {
            self.release_atlas("turned off");
        }
        let divisor = limit.debug_divisor;
        let debug = s.debug
            && input.view_proj_valid != 0
            && input.depth_width >= divisor
            && input.depth_height >= divisor
            && self.ensure_debug_texture(input.depth_width / divisor, input.depth_height / divisor);
        if !s.debug && self.debug.is_some() {
            self.release_debug();
        }
        if !debug && self.debug_shown {
            self.debug_shown = false;
            PUBLISHED.debug_srv.store(std::ptr::null_mut(), Relaxed);
        }
        // P2: the liquid's surface, at a half of the depth's size (a quarter on the low tier; [Liquid] Surface resolution)
        let surface_divisor = if s.surface_divisor > 0 { s.surface_divisor } else { limit.debug_divisor };
        // only while there are particles to draw (films alone are the materials' to show): some 2 s without any, its targets
        // (36 bytes a texel: 300 MB at 4K full size) go
        let particles = self.layers.iter().any(|l| l.alive_seen > 0) || emitting.iter().any(|&e| e) || drops || ampm_live;
        self.surface_quiet = if particles { 0 } else { self.surface_quiet.saturating_add(1) };
        if self.surface_quiet > 120 && self.surface.is_some() {
            self.release_surface();
            log("liquid: the liquid surface's targets released (no particles for a while)");
        }
        let liquid_surface = s.surface
            && self.surface_quiet <= 120
            && input.view_proj_valid != 0
            && input.depth_width >= surface_divisor * 8
            && input.depth_height >= surface_divisor * 8
            && self.ensure_surface(input.depth_width / surface_divisor, input.depth_height / surface_divisor);
        if !s.surface && self.surface.is_some() {
            self.release_surface();
        }

        // ---- the emitters' particles per layer and substep
        let mut emission = Vec::with_capacity(LAYERS);
        for (l, layer_emitters) in emitters.iter().enumerate() {
            let (layers, last) = (&mut self.layers, &self.last_emitter_pos);
            emission.push(split_emitters(layer_emitters, layer_steps[l], h_layer[l], spacing[l], &mut layers[l].accumulators, last));
            let made: u32 = emission[l].total.iter().sum();
            self.ledger.emitted += f64::from(made) * f64::from(spacing[l]).powi(3);
            self.ledger.spacing[l] = spacing[l];
        }
        for e in &commit.emitters {
            self.last_emitter_pos.insert(e.id, e.pos);
        }
        if self.last_emitter_pos.len() > 256 {
            self.last_emitter_pos.clear();
        }
        // a viscous liquid emitted lately keeps its layer's implicit viscosity on until everything there is gone (off first
        // on a clear or when all is gone, then on for what is emitted now: the first frame after a clear ran without it, and
        // a thick jet's first particles left the nozzle as a spray, design section 40)
        for l in 0..LAYERS {
            let layer = &mut self.layers[l];
            if clear_layer[l] || (layer.alive_seen == 0 && !emitting[l] && layer.quiet_frames > SLOTS as u32) {
                layer.viscous = false;
            }
            let d = f64::from(spacing[l]);
            for e in &emitters[l] {
                if e.rate > 0.0 && e.kind >= 0 && (e.kind as usize) < MAX_TYPES {
                    let t = &types[e.kind as usize];
                    // (section 66) a liquid's own viscosity is solved where it is more than the method's: XSPH's smoothing is a
                    // viscosity XSPH_FACTOR / dt M2 / 6 (M2 = int W r^2 dV = 0.2727 h^2 for poly6: 4e-6 m2/s at 1.5 mm and
                    // 960 Hz, four times water's; 2.2e-5 at the coarse 5 mm). It was solved past nu dt / (4 d^2) = 0.01, its
                    // effect a substep: at 1.5 mm no liquid under 0.087 Pa s had any viscosity (a 0.05 Pa s drop rang on at a
                    // seventh of Lamb's damping; an oil's viscosity was none)
                    let nu = f64::from(t.mu0.max(1e-6)) / f64::from(t.density.max(1.0));
                    let h = 2.0 * d;
                    if nu > f64::from(XSPH_FACTOR) / h_layer[l] * 0.2727 * h * h / 6.0 {
                        self.layers[l].viscous = true;
                    }
                }
            }
            let layer = &mut self.layers[l];
            if layer.accumulators.len() > 256 {
                layer.accumulators.clear();
            }
        }

        // ---- constants, one set per layer
        let mut constants = [FrameGpu::zeroed(); LAYERS];
        for l in 0..LAYERS {
            Self::fill_types(&mut constants[l], &types, &wetting, spacing[l], turbid_type);
            // the drops a turbid film makes go to the turbid liquid's own layer, at that layer's particle volume (a fine
            // liquid's films made 5 mm particles on the body before)
            constants[l].atlas_more[2] = spacing[usize::from(fine_drops)].powi(3);
            // (the neural engine: a drop is one of its particles)
            if let Some(v) = self.ampm_rt.as_ref().and_then(|rt| rt.neural_volume()) {
                constants[l].atlas_more[2] = v;
            }
            constants[l].atlas_more[3] = if fine_drops { 1.0 } else { 0.0 };
            self.fill_frame(&mut constants[l], &s, input, &commit, frame_dt, debug, spacing[l], h_layer[l] as f32, self.layers[l].capacity);
            let mut flags = if clear_layer[l] { FLAG_CLEAR } else { 0 };
            if self.layers[l].viscous {
                flags |= FLAG_VISCOUS;
            }
            if s.boundary {
                flags |= FLAG_BOUNDARY;
            }
            if self.pass_through {
                flags |= FLAG_PASS_THROUGH;
            }
            if s.debug_by_type {
                flags |= FLAG_DEBUG_BY_TYPE;
            }
            if s.debug_through {
                flags |= FLAG_DEBUG_THROUGH;
            }
            constants[l].frame_time[3] = f32::from_bits(flags);
            // P2: the surface's size, the layers' spacings, lights 0 - 3
            if let Some(t) = self.surface.as_ref().filter(|_| liquid_surface) {
                constants[l].surface = [t.width as f32, t.height as f32, input.depth_width as f32 / t.width as f32, s.fine_spacing];
            }
            constants[l].surface_more = [light_count.min(4) as f32, s.spacing, crate::ampm_rt::H0 as f32, 0.0];
            constants[l].lights = lights;
        }

        // ---- P1: the meshes' rectangles, the atlas' clock, the surface deposits asked for
        let all_owners = input.owners();
        let record_count = all_owners.len().min(input.record_count as usize);
        let owners = &all_owners[..record_count];
        let mut surface = Vec::new();
        let mut update_dt = 0.0f32;
        let mut film_substeps = 0u32;
        if atlas {
            self.allocate_rects(owners);
            surface = self.take_surface_requests();
            self.atlas_clock += f64::from(steps) * h;
            if self.records.wrapping_sub(self.atlas_cadence) % 4 == 0 && self.atlas_clock > 0.0 {
                update_dt = self.atlas_clock.min(1.0) as f32;
                self.atlas_clock = 0.0;
            }
            if s.film && update_dt > 0.0 {
                film_substeps = ((f64::from(update_dt) / FILM_SUBSTEP).ceil() as u32).clamp(1, 16);
            }
            let tier = ATLAS_TIERS[self.packer.tier];
            for (l, c) in constants.iter_mut().enumerate() {
                c.atlas_params = [tier.size as f32, tier.size as f32, tier.encoding, self.packer.next_rect as f32];
                c.atlas_time[0] = (f64::from(layer_steps[l]) * h_layer[l]) as f32; // the deposits' time (that layer's particles')
                c.atlas_time[1] = update_dt;
                // the turbid film's residue: its liquid's non-volatile part, micrometres of dry matter a micrometre dried leaves
                c.atlas_more[0] = types[turbid_type.min(types.len() - 1)].solids;
                // P1b: the wet tiles are listed on every update; the films flow on the update's frames, in substeps of
                // about 4 ms (at most 16)
                c.film_params = [0.0, 0.0, tier.film_tiles as f32, FILM_WET_MICROMETRES];
                if film_substeps > 0 {
                    c.film_params[0] = film_substeps as f32;
                    c.film_params[1] = update_dt / film_substeps as f32;
                }
            }
        }

        // ---- this slot's uploads: each layer's constants and emitters, the mesh table, record info, rectangles
        let emitter_block = u64::from(MAX_SUBSTEPS) * MAX_EMITTERS as u64 * std::mem::size_of::<EmitterGpu>() as u64;
        let emitter_at = LAYERS as u64 * FRAME_BYTES;
        let table_at = emitter_at + LAYERS as u64 * emitter_block;
        let record_at = table_at + u64::from(MESH_TABLE_SIZE) * 16;
        let rects_at = (record_at + (record_count.max(1) as u64) * 8).div_ceil(16) * 16;
        let wet_records_at = rects_at + u64::from(MAX_RECTS) * 32;
        let wet_record_count = (record_count as u64).min(u64::from(MAX_WET_RECORDS));
        let mpm_at = (wet_records_at + wet_record_count.max(1) * 32).div_ceil(256) * 256;
        let upload_bytes = mpm_at + crate::mpm::MPM_UPLOAD_BYTES;
        if self.upload[slot].as_ref().is_none_or(|u| u.capacity < upload_bytes) {
            if let Some(old) = self.upload[slot].take() {
                self.retire(Some(old.buffer));
            }
            let capacity = upload_bytes + upload_bytes / 2;
            let Some(buffer) = self.buffer(capacity, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ) else {
                self.fail("upload buffer");
                return;
            };
            let none = D3D12_RANGE { Begin: 0, End: 0 };
            let mut mapped: *mut c_void = std::ptr::null_mut();
            if unsafe { buffer.Map(0, Some(&none), Some(&mut mapped)) }.is_err() || mapped.is_null() {
                self.retire(Some(buffer));
                self.fail("upload map");
                return;
            }
            self.upload[slot] = Some(Upload { buffer, data: mapped.cast(), capacity });
        }
        let (table, info) = self.fill_tables(owners); // also the rectangles' profiles
        self.slot_meshes[slot] = owners.iter().map(|o| o.mesh).collect();
        let rect_table = self.packer.rect_table();
        let wet_records = if atlas {
            let meshes: Vec<i32> = owners[..wet_record_count as usize].iter().map(|o| o.mesh).collect();
            Some(self.packer.wet_records(&meshes))
        } else {
            None
        };
        let (up, up_gpu, upload_buffer) = {
            let u = self.upload[slot].as_ref().unwrap();
            (u.data, unsafe { u.buffer.GetGPUVirtualAddress() }, u.buffer.clone())
        };
        for (l, c) in constants.iter_mut().enumerate() {
            c.step[3] = record_count as f32;
            write(up, l as u64 * FRAME_BYTES, bytes_of(c));
            write(up, emitter_at + l as u64 * emitter_block, bytes_of_slice(&emission[l].emitted));
        }
        write(up, table_at, bytes_of_slice(&table));
        write(up, record_at, bytes_of_slice(&info[..record_count.max(1) * 2]));
        write(up, rects_at, bytes_of_slice(&rect_table));
        if let Some(w) = &wet_records {
            write(up, wet_records_at, &bytes_of_slice(w)[..wet_record_count as usize * 32]);
        }
        // (section 75) the MPM solver's frame: its blocks and discs, its header
        let mpm_plan = if mpm_busy && self.ensure_mpm() {
            let plan = self.mpm.plan(&mpm_emitters, &types, frame_dt, s.kill_height);
            write(up, mpm_at, bytes_of_slice(&plan.header));
            write(up, mpm_at + crate::mpm::MPM_HEADER_BYTES, bytes_of_slice(&plan.discs));
            Some(plan)
        } else {
            None
        };

        // ---- the commands
        let coarse_counters = self.layers[LAYER_COARSE].bufs.as_ref().unwrap().counters.clone();
        let mut binds: [Option<LayerBind>; LAYERS] = [None; LAYERS];
        for (l, bind) in binds.iter_mut().enumerate() {
            let layer = &self.layers[l];
            if let Some(b) = layer.bufs.as_ref().filter(|_| run[l]) {
                *bind = Some(LayerBind {
                    cbv: up_gpu + l as u64 * FRAME_BYTES,
                    emitters: up_gpu + emitter_at + l as u64 * emitter_block,
                    uavs: self.layer_uavs(b, &coarse_counters),
                    groups: layer.capacity.div_ceil(GROUP),
                    team_groups: layer.capacity.div_ceil(TEAM_GROUP / TEAM),
                    half: layer.current_half,
                });
            }
        }
        let anchor = binds[LAYER_COARSE].unwrap();
        let stamp_base = STAMPS_PER_FRAME * slot as u32;
        let stamp = |index: u32| unsafe { list.EndQuery(&self.timestamps, D3D12_QUERY_TYPE_TIMESTAMP, stamp_base + index) };
        stamp(0);
        let heap_start = unsafe { heap.GetGPUDescriptorHandleForHeapStart() };
        unsafe {
            list.SetDescriptorHeaps(&[Some(heap.clone())]);
            list.SetComputeRootSignature(&self.root);
            list.SetComputeRootShaderResourceView(2, input.tlas);
            list.SetComputeRootShaderResourceView(3, input.records);
            list.SetComputeRootShaderResourceView(4, up_gpu + record_at);
            list.SetComputeRootShaderResourceView(5, up_gpu + table_at);
            list.SetComputeRootShaderResourceView(7, up_gpu + rects_at);
            list.SetComputeRootDescriptorTable(ROOT_TABLE, heap_start);
        }
        bind_layer(list, &anchor);
        let base_step: [u32; 8] = [0, 0, 0, 0, 0, 0, input.frame as u32, u32::from(s.verify)];
        // the coarse layer, timed substep by substep; then the fine one, timed as a whole
        let coarse = &self.layers[LAYER_COARSE];
        let half = self.record_layer(
            list,
            &anchor,
            LAYER_COARSE,
            layer_steps[LAYER_COARSE],
            &emission[LAYER_COARSE],
            s.iterations,
            s.viscosity_iterations,
            coarse.viscous,
            base_step,
            atlas,
            s.boundary,
            Some(stamp_base),
        );
        self.layers[LAYER_COARSE].current_half = half;
        if let Some(fine) = binds[LAYER_FINE] {
            stamp(STAMP_FINE);
            bind_layer(list, &fine);
            let half = self.record_layer(
                list,
                &fine,
                LAYER_FINE,
                layer_steps[LAYER_FINE],
                &emission[LAYER_FINE],
                s.iterations,
                s.viscosity_iterations.min(limit.fine_viscosity_iterations), // the viscosity's passes a substep
                self.layers[LAYER_FINE].viscous,
                base_step,
                atlas, // the films' drops of a fine liquid
                s.boundary,
                Some(stamp_base + STAMP_FINE_STAGES),
            );
            self.layers[LAYER_FINE].current_half = half;
            bind_layer(list, &anchor);
            stamp(STAMP_FINE + 1);
        }
        // (section 75) the MPM solver, with the coarse layer's frame constants (gravity, the liquid types, wetting, boxes);
        // the discs at t4 for its emission, the layer's emitters bound again after
        if let Some(plan) = mpm_plan.as_ref() {
            self.mpm.record(list, &self.pso, &self.dispatch, plan, &upload_buffer, up_gpu, mpm_at, slot, SLOTS);
            bind_layer(list, &anchor);
        }
        // (section 85) AMPM: its last finished snapshot (drawn on the surface below); the solid bricks its tiles ask for,
        // traced in this frame's acceleration structure (u16 the bricks, u17 the snapshot; the layer bound again after)
        let mut ampm_snap = None;
        let mut built_bricks = false;
        if let (Some(rt), Some(q)) = (self.ampm_rt.as_mut(), self.queue.as_ref()) {
            ampm_snap = rt.take_snapshot(q);
            if let Some((x, j, v)) = ampm_snap.as_ref() {
                if let Some(b) = rt.brick_target(*v) {
                    unsafe {
                        list.SetComputeRootUnorderedAccessView(8 + 16, x.bricks[b].GetGPUVirtualAddress());
                        list.SetComputeRootUnorderedAccessView(8 + 17, x.snaps[*j].GetGPUVirtualAddress());
                        // (diagnostics) the build's fastest surface into the bridge's mark buffer (LiquidAmpmBridge.hlsli)
                        list.SetComputeRootUnorderedAccessView(8 + 7, x.left_mark.GetGPUVirtualAddress());
                    }
                    built_bricks = true;
                    // the reach (ampm_rt::BRICK_REACH: the coarsest level's stencil and wall band); the contact layer's
                    // calibration (the reference's young_scale, young_offset); [3] 1: no room-only look up for the
                    // under-a-sheet test (LIQUID_AMPM_UNDER_RAY=0, diagnostics: the pocket under a body pressed into the floor)
                    let old_under = u32::from(std::env::var("LIQUID_AMPM_UNDER_RAY").is_ok_and(|v| v == "0"));
                    let young = crate::ampm_rt::young_calibration();
                    let st: [u32; 8] = [crate::ampm_rt::BRICK_REACH.to_bits(), young.0.to_bits(), young.1.to_bits(), old_under, 0, 0, 0, 0];
                    dispatch(list, &self.pso[Kernel::AmpmBrickClear as usize], &st, x.map_quads.div_ceil(GROUP), 1);
                    dispatch(list, &self.pso[Kernel::AmpmBricks as usize], &st, x.max_requests, 1);
                    rt.bricks_built(b, *v);
                    bind_layer(list, &anchor);
                }
            }
        }
        // the layers' bindings with the halves their particles ended in
        let mut ends = binds;
        for (l, end) in ends.iter_mut().enumerate() {
            if let Some(b) = end.as_mut() {
                b.half = self.layers[l].current_half;
            }
        }
        let anchor = ends[LAYER_COARSE].unwrap();
        let mut step = base_step;
        step[3] = anchor.half;
        let mut left_ran = false;
        if atlas {
            let deposits: Vec<LayerBind> = (0..LAYERS).filter(|&l| layer_steps[l] > 0).filter_map(|l| ends[l]).collect();
            let mpm_groups = if mpm_plan.is_some() { self.mpm.laid().div_ceil(GROUP) } else { 0 };
            let left = ampm_snap.as_ref().map(|(x, j, _)| unsafe { (x.snaps[*j].GetGPUVirtualAddress(), x.left_mark.GetGPUVirtualAddress()) });
            left_ran = self.record_atlas(list, &step, &deposits, &anchor, &surface, update_dt, owners, film_substeps, up_gpu, heap_start, mpm_groups, left, input.record_count);
            // their counts, read back with the frame's slot
            if let (true, Some((x, _, _))) = (left_ran, ampm_snap.as_ref()) {
                unsafe {
                    list.ResourceBarrier(&[transition(&x.left_mark, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE)]);
                    list.CopyBufferRegion(&self.readback, slot as u64 * READBACK_SLOT_BYTES + READBACK_LEFT_AT, &x.left_mark, 260, 44);
                    list.ResourceBarrier(&[transition(&x.left_mark, D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS)]);
                }
            }
            // a coarse liquid's particles that landed in the fine layer: to the coarse layer (its next frame takes them in)
            if let Some(fine) = ends[LAYER_FINE].filter(|_| layer_steps[LAYER_FINE] > 0) {
                bind_layer(list, &fine);
                let mut st = step;
                st[3] = fine.half;
                dispatch(list, &self.pso[Kernel::Handover as usize], &st, fine.groups, 1);
                bind_layer(list, &anchor);
            }
            if wet_record_count > 0 {
                if let Some(wet) = self.atlas.as_ref().map(|a| a.wet_records.clone()) {
                    unsafe {
                        list.ResourceBarrier(&[transition(&wet, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COPY_DEST)]);
                        list.CopyBufferRegion(&wet, 0, &upload_buffer, wet_records_at, wet_record_count * 32);
                        list.ResourceBarrier(&[transition(&wet, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE)]);
                    }
                }
            }
        }
        // ---- P2: the liquid's surface (section 15): both layers' particles splatted, the front smoothed, normals and the
        // lights' reach; Unity composites it before its transparent pass
        if liquid_surface {
            if let Some(t) = &self.surface {
                let (gx, gy) = (t.width.div_ceil(8), t.height.div_ceil(8));
                let (a12, b12) = (t.a12.clone(), t.b12.clone());
                let texture_pass = |k: Kernel, st: &[u32; 8]| unsafe {
                    list.SetPipelineState(&self.pso[k as usize]);
                    list.SetComputeRoot32BitConstants(1, 8, st.as_ptr().cast(), 0);
                    list.Dispatch(gx, gy, 1);
                    list.ResourceBarrier(&[uav_barrier()]);
                };
                unsafe {
                    list.ResourceBarrier(&[
                        transition(&a12, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS),
                        transition(&b12, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS),
                    ]);
                }
                texture_pass(Kernel::SurfaceClear, &step);
                for b in ends.iter().flatten() {
                    bind_layer(list, b);
                    let mut st = step;
                    st[3] = b.half;
                    unsafe {
                        list.SetPipelineState(&self.pso[Kernel::SurfaceSplat as usize]);
                        list.SetComputeRoot32BitConstants(1, 8, st.as_ptr().cast(), 0);
                        list.Dispatch(b.groups.max(1), 1, 1);
                        list.ResourceBarrier(&[uav_barrier()]);
                    }
                }
                // (section 85) AMPM's particles as of its last finished snapshot (u17)
                if let Some((x, j, _)) = ampm_snap.as_ref() {
                    unsafe { list.SetComputeRootUnorderedAccessView(8 + 17, x.snaps[*j].GetGPUVirtualAddress()) };
                    // twice: the front, then the kernels at it (LiquidAmpmSplat); the snapshot's particles moved on by their
                    // velocity to this frame's time ([0] seconds, float bits; at most 0.1 s)
                    let late = self.ampm_rt.as_ref().map_or(0.0, |r| (commit.time - r.snapshot_time()).clamp(0.0, 0.1)) as f32;
                    for pass in 0..2u32 {
                        let mut st = step;
                        st[0] = late.to_bits();
                        st[1] = pass;
                        dispatch(list, &self.pso[Kernel::AmpmSplat as usize], &st, x.capacity.div_ceil(GROUP), 1);
                    }
                }
                bind_layer(list, &anchor);
                texture_pass(Kernel::SurfaceResolve, &step);
                for pass in 0..4u32 {
                    let mut st = step;
                    st[0] = pass; // four times (ping-pong: it ends where it began)
                    texture_pass(Kernel::SurfaceFilter, &st);
                }
                texture_pass(Kernel::SurfaceShade, &step);
                unsafe {
                    list.ResourceBarrier(&[
                        transition(&a12, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON),
                        transition(&b12, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON),
                    ]);
                }
                PUBLISHED.surface_a.store(t.a_srv.as_raw(), Relaxed);
                PUBLISHED.surface_b.store(t.b_srv.as_raw(), Relaxed);
                PUBLISHED.surface_width.store(t.width as i32, Relaxed);
                PUBLISHED.surface_height.store(t.height as i32, Relaxed);
            }
        } else if self.surface.is_some() {
            PUBLISHED.surface_a.store(std::ptr::null_mut(), Relaxed);
        }
        let stamp = |index: u32| unsafe { list.EndQuery(&self.timestamps, D3D12_QUERY_TYPE_TIMESTAMP, stamp_base + index) };
        stamp(STAMP_ATLAS);
        self.slot_atlas[slot] = atlas;
        self.slot_left[slot] = left_ran;
        self.slot_bricks[slot] = (built_bricks && left_ran, frame_dt, commit.time);
        // (the probe reads the step and time from slot_bricks too)
        self.slot_atlas_update[slot] = atlas && update_dt > 0.0;
        if debug {
            if let Some(d) = &self.debug {
                let (gx, gy) = (d.width.div_ceil(8), d.height.div_ceil(8));
                let tex12 = d.tex12.clone();
                unsafe {
                    list.ResourceBarrier(&[transition(&tex12, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS)]);
                    list.SetPipelineState(&self.pso[Kernel::DebugClear as usize]);
                    list.SetComputeRoot32BitConstants(1, 8, step.as_ptr().cast(), 0);
                    list.Dispatch(gx, gy, 1);
                    list.ResourceBarrier(&[uav_barrier()]);
                    // each layer's particles, with its own constants (its points' size) and half
                    for b in ends.iter().flatten() {
                        bind_layer(list, b);
                        let mut st = step;
                        st[3] = b.half;
                        list.SetPipelineState(&self.pso[Kernel::DebugSplat as usize]);
                        list.SetComputeRoot32BitConstants(1, 8, st.as_ptr().cast(), 0);
                        list.Dispatch(b.groups.max(1), 1, 1);
                        list.ResourceBarrier(&[uav_barrier()]);
                    }
                    bind_layer(list, &anchor);
                    list.SetPipelineState(&self.pso[Kernel::DebugResolve as usize]);
                    list.SetComputeRoot32BitConstants(1, 8, step.as_ptr().cast(), 0);
                    list.Dispatch(gx, gy, 1);
                    list.ResourceBarrier(&[uav_barrier()]);
                    list.ResourceBarrier(&[transition(&tex12, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON)]);
                }
                self.debug_shown = true;
                PUBLISHED.debug_srv.store(d.srv.as_raw(), Relaxed);
                PUBLISHED.debug_width.store(d.width as i32, Relaxed);
                PUBLISHED.debug_height.store(d.height as i32, Relaxed);
            }
        }
        // (design section 55) the liquid's own check of its solids, every frame (a thread per record, ten short rays each for
        // the closed ones), into the coarse layer's counters
        if !owners.is_empty() {
            unsafe {
                bind_layer(list, &anchor);
                list.SetPipelineState(&self.pso[Kernel::SolidProbe as usize]);
                list.SetComputeRoot32BitConstants(1, 8, step.as_ptr().cast(), 0);
                list.Dispatch((owners.len() as u32).div_ceil(GROUP), 1, 1);
                list.ResourceBarrier(&[uav_barrier()]);
            }
        }
        // (design section 54) a picture of the liquid's world asked for: drawn now, as the liquid met it this frame
        let request = state::shared().world_request.take();
        if let Some((centre, extent, room, cell)) = request.filter(|_| self.world.is_none()) {
            let cell = cell.clamp(128, 1024);
            let (width, height) = (cell * 3, cell * 6);
            let bytes = u64::from(width) * u64::from(height) * 4;
            let buffer = self.uav_buffer(bytes);
            let readback = buffer.as_ref().and_then(|_| self.buffer(bytes, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST));
            if let (Some(buffer), Some(readback)) = (buffer, readback) {
                let constants = [cell, centre[0].to_bits(), centre[1].to_bits(), 0, centre[2].to_bits(), extent.max(0.05).to_bits(), room.max(0.1).to_bits(), 0];
                let va = unsafe { buffer.GetGPUVirtualAddress() };
                unsafe {
                    bind_layer(list, &anchor);
                    list.SetComputeRootUnorderedAccessView(8 + 9, va);
                    list.SetPipelineState(&self.pso[Kernel::WorldView as usize]);
                    list.SetComputeRoot32BitConstants(1, 8, constants.as_ptr().cast(), 0);
                    list.Dispatch(width.div_ceil(8), height.div_ceil(8), 1);
                    list.ResourceBarrier(&[uav_barrier()]);
                    for b in ends.iter().flatten() {
                        bind_layer(list, b);
                        list.SetComputeRootUnorderedAccessView(8 + 9, va);
                        let mut st = constants;
                        st[3] = b.half;
                        list.SetPipelineState(&self.pso[Kernel::WorldSplat as usize]);
                        list.SetComputeRoot32BitConstants(1, 8, st.as_ptr().cast(), 0);
                        list.Dispatch(b.groups.max(1), 1, 1);
                        list.ResourceBarrier(&[uav_barrier()]);
                    }
                    bind_layer(list, &anchor);
                    list.ResourceBarrier(&[transition(&buffer, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE)]);
                    list.CopyBufferRegion(&readback, 0, &buffer, 0, bytes);
                }
                // the records it shows, for its legend
                let records: Vec<[i32; 8]> = owners
                    .iter()
                    .enumerate()
                    .map(|(r, o)| {
                        let flags = info.get(r * 2 + 1).copied().unwrap_or(0) as i32;
                        [o.mesh, flags, o.kind as i32, o.slot as i32, o.room as i32, (o.index_count / 3) as i32, o.material, r as i32]
                    })
                    .collect();
                self.world = Some((slot, buffer, readback, width, height, records));
            } else {
                log("liquid: no memory for the world's picture");
            }
        }
        unsafe { list.EndQuery(&self.timestamps, D3D12_QUERY_TYPE_TIMESTAMP, stamp_base + STAMPS_PER_FRAME - 1) };
        // the statistics and the times, read back when this slot comes round again
        let readback_at = slot as u64 * READBACK_SLOT_BYTES;
        let neural_drops = self.atlas.is_some() && self.ampm_rt.as_ref().is_some_and(|rt| rt.neural_volume().is_some());
        if neural_drops && self.zero.is_none() {
            self.zero = self.buffer(16, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COMMON);
        }
        let zero = self.zero.clone();
        let mut drops_copied = false;
        for l in 0..LAYERS {
            let Some(b) = self.layers[l].bufs.as_ref().filter(|_| run[l]) else {
                continue;
            };
            let at = readback_at + l as u64 * READBACK_LAYER_BYTES;
            unsafe {
                list.ResourceBarrier(&[transition(&b.counters, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE)]);
                list.CopyBufferRegion(&self.readback, at, &b.counters, 0, COUNTER_BYTES);
                list.ResourceBarrier(&[transition(&b.counters, D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS)]);
                // P1: the room meshes the deposits asked rectangles for
                list.ResourceBarrier(&[transition(&b.requests, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE)]);
                list.CopyBufferRegion(&self.readback, at + COUNTER_BYTES, &b.requests, 0, REQUEST_BYTES);
                list.ResourceBarrier(&[transition(&b.requests, D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS)]);
            }
        }
        unsafe {
            // P1b: how many tiles are wet (LiquidTileList's count, from the last update) and the drops waiting
            if let Some(film_tiles) = self.atlas.as_ref().map(|a| a.film_tiles.clone()) {
                list.ResourceBarrier(&[transition(&film_tiles, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE)]);
                list.CopyBufferRegion(&self.readback, readback_at + READBACK_FILM_AT, &film_tiles, 0, 4);
                list.CopyBufferRegion(&self.readback, readback_at + READBACK_FILM_AT + 4, &film_tiles, FILM_SPAWN_AT, 4);
                // the neural engine: the drops queue whole, and its count set back (the bridge's own layers take none)
                if neural_drops {
                    if let Some(zero) = zero.as_ref() {
                        list.CopyBufferRegion(&self.readback, readback_at + READBACK_DROPS_AT, &film_tiles, FILM_SPAWN_AT, READBACK_DROPS_BYTES);
                        list.ResourceBarrier(&[transition(&film_tiles, D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_COPY_DEST)]);
                        list.CopyBufferRegion(&film_tiles, FILM_SPAWN_AT, zero, 0, 4);
                        list.ResourceBarrier(&[transition(&film_tiles, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_COPY_SOURCE)]);
                        drops_copied = true;
                    }
                }
                list.ResourceBarrier(&[transition(&film_tiles, D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS)]);
            }
            // only the stamps this frame wrote (resolving one never written is invalid: the substeps not run, found by
            // WARP's debug layer): begin, frame start and the coarse substeps', the fine layer's, the atlas' and the last
            let stamps_at = readback_at + READBACK_STAMPS_AT;
            if let Some(p) = self.profile.as_ref() {
                p.resolve(list);
            }
            list.ResolveQueryData(&self.timestamps, D3D12_QUERY_TYPE_TIMESTAMP, stamp_base, 2 + 4 * layer_steps[LAYER_COARSE], &self.readback, stamps_at);
            if run[LAYER_FINE] {
                list.ResolveQueryData(
                    &self.timestamps,
                    D3D12_QUERY_TYPE_TIMESTAMP,
                    stamp_base + STAMP_FINE,
                    2,
                    &self.readback,
                    stamps_at + u64::from(STAMP_FINE) * 8,
                );
                // its stages (from after its frame start; slot 0 of the region is never written)
                list.ResolveQueryData(
                    &self.timestamps,
                    D3D12_QUERY_TYPE_TIMESTAMP,
                    stamp_base + STAMP_FINE_STAGES + 1,
                    1 + 4 * layer_steps[LAYER_FINE].min(MAX_SUBSTEPS),
                    &self.readback,
                    stamps_at + u64::from(STAMP_FINE_STAGES + 1) * 8,
                );
            }
            list.ResolveQueryData(
                &self.timestamps,
                D3D12_QUERY_TYPE_TIMESTAMP,
                stamp_base + STAMP_ATLAS,
                2,
                &self.readback,
                stamps_at + u64::from(STAMP_ATLAS) * 8,
            );
        }
        if self.dump_on {
            self.record_dump(list, &run, &ends);
        }
        self.slot_has_data[slot] = true;
        for (l, layer) in self.layers.iter_mut().enumerate() {
            layer.slot_steps[slot] = layer_steps[l];
            layer.slot_ran[slot] = run[l];
        }
        self.slot_debug[slot] = debug;
        PUBLISHED.stat(counter::COUNT, layer_steps[LAYER_COARSE] as i32);
        PUBLISHED.stat(STAT_FINE_STEPS, layer_steps[LAYER_FINE] as i32);
        PUBLISHED.stats[counter::COUNT + 1].fetch_add(1, Relaxed);
        PUBLISHED.stat(counter::COUNT + 2, 1);
        // the ray tracing passes that follow see everything the liquid wrote
        unsafe { list.ResourceBarrier(&[uav_barrier()]) };
    }
}

impl Drop for System {
    fn drop(&mut self) {
        // (section 84) the pipelines' thread stops after the pipeline it is making (it holds the device)
        if let Some(build) = self.pipelines.take() {
            build.cancel.store(true, std::sync::atomic::Ordering::Relaxed);
            let _ = build.handle.join();
        }
        // what is still alive leaves the ledger (the GPU is done with it: the bridge waited before destroying)
        for (_, (bytes, category)) in self.owned.drain() {
            state::track_memory(category, -bytes);
        }
        self.memory = [0, 0];
        self.publish_memory();
        use std::sync::atomic::Ordering::Relaxed;
        // The liquid surface's views too (2026-11-13, the merged build's log: "d3d11: RegisterNativeTexture could
        // not get texture" every frame after a native restart in the main game). Left published, lq_get_surface went on
        // handing LiquidSystem.cs the views this drop releases, until the next system drew a surface of its own - never,
        // in a scene without liquid, where its frames stop at the idle check - and Unity was given a released D3D11 view
        // each frame. (drop runs before the fields go: the views are withdrawn while they still exist)
        PUBLISHED.surface_a.store(std::ptr::null_mut(), Relaxed);
        PUBLISHED.surface_b.store(std::ptr::null_mut(), Relaxed);
        PUBLISHED.surface_width.store(0, Relaxed);
        PUBLISHED.surface_height.store(0, Relaxed);
        PUBLISHED.debug_srv.store(std::ptr::null_mut(), Relaxed);
        PUBLISHED.debug_width.store(0, Relaxed);
        PUBLISHED.debug_height.store(0, Relaxed);
        // (2026-11-18) the wetness atlas' views too: left published, LiquidSystem.cs wrapped a released D3D11 view until the
        // next system's atlas came
        PUBLISHED.atlas_srv.store(std::ptr::null_mut(), Relaxed);
        PUBLISHED.atlas_types_srv.store(std::ptr::null_mut(), Relaxed);
        PUBLISHED.atlas_width.store(0, Relaxed);
        PUBLISHED.atlas_height.store(0, Relaxed);
        PUBLISHED.atlas_generation.fetch_add(1, Relaxed);
        PUBLISHED.atlas_srv.store(std::ptr::null_mut(), Relaxed);
        PUBLISHED.atlas_types_srv.store(std::ptr::null_mut(), Relaxed);
        PUBLISHED.atlas_width.store(0, Relaxed);
        PUBLISHED.atlas_height.store(0, Relaxed);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn kernels_in_order() {
        let order = [
            (Kernel::FrameBegin, "LiquidFrameBegin"),
            (Kernel::Scatter, "LiquidScatter"),
            (Kernel::Lambda, "LiquidLambda"),
            (Kernel::Apply, "LiquidApply"),
            (Kernel::DebugResolve, "LiquidDebugResolve"),
            (Kernel::WorldView, "LiquidWorldView"),
            (Kernel::WorldSplat, "LiquidWorldSplat"),
            (Kernel::SolidProbe, "LiquidSolidProbe"),
            (Kernel::SurfaceDeposit, "LiquidSurfaceDeposit"),
            (Kernel::AtlasClear, "LiquidAtlasClear"),
            (Kernel::AtlasGutter, "LiquidAtlasGutter"),
            (Kernel::Walls, "LiquidWalls"),
            (Kernel::TileWetClear, "LiquidTileWetClear"),
            (Kernel::FilmLoad, "LiquidFilmLoad"),
            (Kernel::FilmApply, "LiquidFilmApply"),
            (Kernel::FilmStore, "LiquidFilmStore"),
            (Kernel::FilmDrops, "LiquidFilmDrops"),
            (Kernel::FilmSeams, "LiquidFilmSeams"),
            (Kernel::SpawnDone, "LiquidSpawnDone"),
            (Kernel::SurfaceClear, "LiquidSurfaceClear"),
            (Kernel::SurfaceFilter, "LiquidSurfaceFilter"),
            (Kernel::SurfaceShade, "LiquidSurfaceShade"),
            (Kernel::Layer, "LiquidLayer"),
            (Kernel::LayerCurvature, "LiquidLayerCurvature"),
            (Kernel::SurfaceTension, "LiquidSurfaceTension"),
            (Kernel::MpmReset, "MpmReset"),
            (Kernel::MpmG2P, "MpmG2P"),
            (Kernel::MpmEmit, "MpmEmit"),
            (Kernel::MpmArgs, "MpmArgs"),
            (Kernel::MpmFilm, "MpmFilm"),
            (Kernel::AmpmBrickClear, "LiquidAmpmBrickClear"),
            (Kernel::AmpmBricks, "LiquidAmpmBricks"),
            (Kernel::AmpmSplat, "LiquidAmpmSplat"),
            (Kernel::AmpmLeftovers, "LiquidAmpmLeftovers"),
            (Kernel::AmpmLeftoversDone, "LiquidAmpmLeftoversDone"),
            (Kernel::AmpmMotionProbe, "LiquidAmpmMotionProbe"),
        ];
        for (k, name) in order {
            assert_eq!(KERNELS[k as usize], name);
        }
        assert_eq!(KERNELS.len(), KERNEL_COUNT);
        assert_eq!(Kernel::AmpmMotionProbe as usize + 1, KERNEL_COUNT);
    }

    #[test]
    fn xsph_factor_matches_the_shader() {
        let source = include_str!("../../../Liquid.hlsl");
        assert!(source.contains(&format!("static const float XsphFactor = {XSPH_FACTOR};")), "XsphFactor in Liquid.hlsl is not {XSPH_FACTOR}");
    }

    #[test]
    fn fixed_substeps() {
        let h = 1.0 / 480.0;
        // a 60 fps frame: 8 substeps, the remainder carried
        let (steps, t) = substeps(0.0, 1.0 / 60.0 + 1e-9, h, 16);
        assert_eq!(steps, 8);
        assert!((t - 8.0 * h).abs() < 1e-12);
        // a stall: at most 16, the rest dropped
        let (steps, t) = substeps(0.0, 1.0, h, 16);
        assert_eq!((steps, t), (16, 1.0));
        // a tier that allows 8 at 30 fps: the liquid runs slower (half the frame's time dropped), the substep stays 1/480 s
        let now = 1.0 / 30.0 + 1e-9;
        assert_eq!(substeps(0.0, now, h, 8), (8, now));
        // the clock not moving: nothing
        assert_eq!(substeps(2.0, 2.0, h, 16), (0, 2.0));
    }

    #[test]
    fn tiers_cap_the_settings() {
        let mut s = Settings { tier: 2, capacity: 1 << 20, iterations: 8, max_substeps: 16, ..Settings::default() };
        apply_tier(&mut s);
        assert_eq!((s.capacity, s.iterations, s.max_substeps, s.viscosity_iterations), (65536, 2, 8, 4));
        let mut s = Settings { tier: 7, ..Settings::default() }; // out of range: the low tier
        apply_tier(&mut s);
        assert_eq!(s.max_substeps, 8);
    }

    #[test]
    fn emitters_split_over_substeps() {
        let e = EmitterInput {
            id: 3,
            kind: 0,
            pos: [0.0, 1.0, 0.0],
            dir: [0.0, -2.0, 0.0],
            rate: 1e-4, // 0.1 L/s
            speed: 0.0,
            spread: 10.0,
            vel: [0.0; 3],
            spacing: 0.0,
            duration: 0.0,
        };
        let mut acc = HashMap::new();
        let mut last = HashMap::new();
        last.insert(3, [0.0, 0.0, 0.0]);
        let h = 1.0 / 480.0;
        let em = split_emitters(&[e], 8, h, 0.005, &mut acc, &last);
        // 0.1 L/s at 5 mm spacing: 800 particles a second, 1.67 a substep
        let total: u32 = em.total.iter().sum();
        assert!((13..=14).contains(&total), "{total}");
        let first = em.emitted.iter().find(|g| g.count > 0).unwrap();
        assert_eq!(first.dir, [0.0, -1.0, 0.0]);
        assert!(first.pos[1] > 0.0 && first.pos[1] <= 1.0); // moved along the frame from where it was
        // no speed given: the nozzle is half a spacing wide and the speed follows from the rate
        assert!((first.radius - 0.0025).abs() < 1e-7);
        assert!((first.speed - 1e-4 / (std::f32::consts::PI * 0.0025 * 0.0025)).abs() < 1e-3);
        assert_eq!(em.count[..8].iter().filter(|&&c| c > 1).count(), 0);
        // the fraction is carried: the next frame emits the rest
        assert!(acc[&3].fraction >= 0.0 && acc[&3].fraction < 1.0);
        assert_eq!(acc[&3].emitted, total);
    }

    #[test]
    fn emitter_duration_in_simulated_time() {
        // 4 mL/s for 0.15 s at 1.5 mm: 0.6 mL, 177.8 particles, whatever the frames (60, 30 and 120 a second at 960 Hz; at
        // 13 a second the frame also covers 32, the most: the host falls behind, and the game clock runs ahead)
        let volume = 0.0015f64.powi(3);
        for substeps_a_frame in [16u32, 32, 8] {
            let e = EmitterInput { id: 7, kind: 0, pos: [0.0; 3], dir: [0.0, -1.0, 0.0], rate: 4e-6, speed: 2.0, spread: 0.0, vel: [0.0; 3], spacing: 0.0, duration: 0.15 };
            let mut acc = HashMap::new();
            let last = HashMap::new();
            let mut total = 0u32;
            for _ in 0..40 {
                let em = split_emitters(&[e], substeps_a_frame, 1.0 / 960.0, 0.0015, &mut acc, &last);
                total += em.total.iter().sum::<u32>();
            }
            let want = 4e-6 * 0.15 / volume;
            assert!((f64::from(total) - want).abs() <= 1.0, "{total} particles, {want:.1} wanted ({substeps_a_frame} substeps a frame)");
        }
    }
}
