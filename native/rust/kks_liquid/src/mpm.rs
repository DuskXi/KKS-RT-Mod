//! The MPM solver's host (docs/liquid, the design, section 75): its one buffer (u17: header, counters, particles, the
//! sparse grid's hash, blocks and nodes; LiquidMpm.hlsli lays it out), the frame's ten-step blocks (each its step, speed of
//! sound and the discs its streams lay, as the offline coach does, section 73), the passes, its counters read back and its
//! particles dumped for the offline runner. For the liquids that ask for it (a type's value 22, F.y); the others stay the
//! particle layers'. The System makes and frees its resources (counted in the memory ledger) and hands them over. MIT.

use std::collections::HashMap;

use windows::Win32::Graphics::Direct3D12::*;

use crate::gpu::{EmitterGpu, GROUP};
use crate::state::{log, EmitterInput, LiquidType};
use crate::system::{transition, uav_barrier, Kernel, DUMP_FLOATS};

/// the grid's cell, m (its particles half that apart, eight a cell: the engine's fine spacing; the coach at 2 mm stayed one
/// mass where the particle layers broke up, section 74)
pub const MPM_DX: f32 = 0.002;
pub const MPM_CAPACITY: u32 = 131_072;
pub const MPM_BLOCKS: u32 = 16_384;
pub const MPM_HASH: u32 = 65_536;
/// discs laid a frame at most
pub const MPM_DISCS: usize = 2048;
pub const MPM_HEADER_BYTES: u64 = 256;
pub const MPM_COUNTER_BYTES: u64 = 256;
/// a frame slot's readback: the counters, then the MPM passes' two GPU timestamps
pub const MPM_READBACK_SLOT: u64 = 512;
const MPM_STAMPS_AT: u64 = MPM_COUNTER_BYTES;
/// frames between the timing lines in the log (LIQUID_MPM_TIMING=<frames> sets it)
fn timing_frames() -> u32 {
    static FRAMES: std::sync::OnceLock<u32> = std::sync::OnceLock::new();
    *FRAMES.get_or_init(|| std::env::var("LIQUID_MPM_TIMING").ok().and_then(|v| v.parse().ok()).filter(|&n: &u32| n > 0).unwrap_or(240))
}
/// LIQUID_PROFILE: timestamps a frame slot for the passes one by one (two a dispatch; a frame with more stops timing)
pub const PROFILE_STAMPS: u32 = 32768;

/// LIQUID_PROFILE: every MPM dispatch timed on its own, summed per kernel (the System makes the heap and the readback)
pub struct Profile {
    pub heap: ID3D12QueryHeap,
    pub readback: ID3D12Resource,
    pub data: *const u8,
    pub slot_kernels: Vec<Vec<u8>>,
    sums: [f64; 32],
    counts: [u64; 32],
    frames: u32,
}

impl Profile {
    pub fn new(heap: ID3D12QueryHeap, readback: ID3D12Resource, data: *const u8, slots: usize) -> Profile {
        Profile { heap, readback, data, slot_kernels: vec![Vec::new(); slots], sums: [0.0; 32], counts: [0; 32], frames: 0 }
    }
}
/// a slot's upload: the header, then the discs
pub const MPM_UPLOAD_BYTES: u64 = MPM_HEADER_BYTES + MPM_DISCS as u64 * std::mem::size_of::<EmitterGpu>() as u64;
const PARTICLE_BYTES: u64 = 160;
const NODE_BYTES: u64 = 96;
/// the speed of sound, m/s: 10 x the fastest particle or stream between these (weakly compressible: under 1 % density
/// change; under 8 the pressure's tension cap nears the surface tension's gamma / dx and the surface pulled apart), moving
/// 5 % a block at most either way (a jump of the stiffness pumped a drop's pressure: section 73)
const SOUND_MOST: f32 = 12.0;
const SOUND_LEAST: f32 = 8.0;
const SOUND_CHANGE: f32 = 1.05;
/// the step: this many cells at the speed of sound plus the fastest flow
const CFL: f32 = 0.3;
/// blocks of ten steps a frame at most (a longer frame's rest is dropped: slower, not unstable)
const MOST_BLOCKS: usize = 400;
/// the streams enter this many cells ahead of their outlet: a disc laid on the outlet's own surface is within half a cell
/// of a solid and held there (the wall's grip, section 73), where a real outlet is a hole, not a wall; at two cells the
/// disc's B-spline (1.5 cells) touches no node of it
const INFLOW_CELLS: f32 = 2.0;

pub fn buffer_bytes() -> u64 {
    let (p, b, h) = (u64::from(MPM_CAPACITY), u64::from(MPM_BLOCKS), u64::from(MPM_HASH));
    MPM_HEADER_BYTES + MPM_COUNTER_BYTES + p * PARTICLE_BYTES + h * 12 + b * (16 + 12) + b * 64 * NODE_BYTES
}

/// the dump's bytes: the counters, then every particle slot
pub fn dump_bytes() -> u64 {
    MPM_COUNTER_BYTES + u64::from(MPM_CAPACITY) * PARTICLE_BYTES
}

#[derive(Clone, Copy, Default)]
struct Stream {
    volume: f64,  // m3 waiting for a disc
    travel: f64,  // m the stream moved since its last disc
    elapsed: f64, // s it has emitted (its duration)
}

/// One block of ten steps: its step, stiffness and solvent modulus, its discs (their records' place in the upload, their
/// particles)
#[derive(Clone, Copy, Debug)]
pub struct Block {
    pub dt: f32,
    pub kappa: f32,
    pub gv: f32,
    pub first_disc: u32,
    pub discs: u32,
    pub laid: u32,
}

pub struct Plan {
    pub blocks: Vec<Block>,
    pub discs: Vec<EmitterGpu>,
    pub header: [u32; 64],
}

pub struct Mpm {
    pub buffer: Option<ID3D12Resource>,
    /// the block lists' sizes as indirect dispatch arguments (worked, cleared, new: 12 bytes each)
    pub args: Option<ID3D12Resource>,
    pub readback: Option<(ID3D12Resource, *const u8)>,
    pub dump: Option<(ID3D12Resource, *const u8)>,
    pub reset: bool,
    /// the grid made anew at the next frame (the blocks the liquid left behind given back): half the blocks are taken
    rehash: bool,
    rehash_hold: u32, // frames before the counters can show the new grid
    laid: u32,        // particles laid since the last clear (their slots: the particle kernels' range)
    origin: Option<[f32; 3]>,
    streams: HashMap<i32, Stream>,
    sound: f32,
    pub fastest_seen: f32,
    pub alive_seen: u32,
    pub blocks_seen: u32,
    pub died_seen: u32,
    pub lost_seen: u32,
    slot_ran: Vec<bool>,
    frames: u64,
    /// GPU timestamps round its passes (two a frame slot; the System makes the heap)
    pub stamps: Option<ID3D12QueryHeap>,
    pub profile: Option<Profile>,
    slot_steps: Vec<u32>,
    filmed_seen: u32,
    timing: (f64, u64, u32), // GPU ms, steps, frames since the last timing line
    record_cpu: (f64, u64),  // CPU ms spent recording its passes, steps recorded, since the last timing line
}

impl Default for Mpm {
    fn default() -> Self {
        Self::new()
    }
}

impl Mpm {
    pub fn new() -> Mpm {
        Mpm {
            buffer: None,
            args: None,
            readback: None,
            dump: None,
            reset: true,
            rehash: false,
            rehash_hold: 0,
            laid: 0,
            origin: None,
            streams: HashMap::new(),
            sound: SOUND_MOST,
            fastest_seen: 0.0,
            alive_seen: 0,
            blocks_seen: 0,
            died_seen: 0,
            lost_seen: 0,
            slot_ran: Vec::new(),
            frames: 0,
            stamps: None,
            profile: None,
            slot_steps: Vec::new(),
            filmed_seen: 0,
            timing: (0.0, 0, 0),
            record_cpu: (0.0, 0),
        }
    }

    /// a clear start: no particles, the hash empty, the streams forgotten (the buffer kept)
    pub fn clear(&mut self) {
        self.reset = true;
        self.origin = None;
        self.streams.clear();
        self.sound = SOUND_MOST;
        self.fastest_seen = 0.0;
        self.alive_seen = 0;
        self.blocks_seen = 0;
        self.died_seen = 0;
        self.lost_seen = 0;
        self.frames = 0;
        self.laid = 0;
        self.rehash = false;
        self.rehash_hold = 0;
    }

    /// running: anything laid since the last clear (its particles' slots are a high-water mark), or a stream on
    /// the particle slots laid since the last clear (the particle kernels' range)
    pub fn laid(&self) -> u32 {
        self.laid
    }

    pub fn busy(&self, emitters: &[EmitterInput]) -> bool {
        self.alive_seen > 0 || self.frames > 0 || emitters.iter().any(|e| e.rate > 0.0)
    }

    /// the counters this slot copied, when it comes round again (its fence passed): the particles' slots used, the blocks,
    /// the fastest particle of the frame's last block, those gone (under the kill height, out of the grid) or not laid
    pub fn read_back(&mut self, slot: usize, frequency: u64) {
        if !self.slot_ran.get(slot).copied().unwrap_or(false) {
            return;
        }
        self.slot_ran[slot] = false;
        let Some((_, data)) = self.readback.as_ref() else {
            return;
        };
        let data = *data;
        let at = slot as u64 * MPM_READBACK_SLOT;
        if let (Some(p), true) = (self.profile.as_mut(), frequency > 0) {
            let kernels = std::mem::take(&mut p.slot_kernels[slot]);
            let base = slot as u64 * u64::from(PROFILE_STAMPS) * 8;
            let stamp = |i: u64| -> u64 { unsafe { std::ptr::read_unaligned(p.data.add((base + i * 8) as usize).cast::<u64>()) } };
            for (i, &k) in kernels.iter().enumerate() {
                let (a, b) = (stamp(2 * i as u64), stamp(2 * i as u64 + 1));
                if b >= a {
                    p.sums[usize::from(k)] += (b - a) as f64 * 1000.0 / frequency as f64;
                    p.counts[usize::from(k)] += 1;
                }
            }
            if !kernels.is_empty() {
                p.frames += 1;
            }
            if p.frames >= timing_frames() {
                let first = Kernel::MpmReset as usize;
                let mut rows: Vec<(usize, f64, u64)> = (0..32).filter(|&k| p.counts[k] > 0).map(|k| (k, p.sums[k], p.counts[k])).collect();
                rows.sort_by(|a, b| b.1.partial_cmp(&a.1).unwrap_or(std::cmp::Ordering::Equal));
                let total: f64 = rows.iter().map(|r| r.1).sum();
                let text: Vec<String> = rows
                    .iter()
                    .map(|&(k, ms, n)| format!("{} {:.3} ms ({:.1} us x {:.0})", crate::system::KERNELS[first + k], ms / f64::from(p.frames), ms * 1000.0 / n as f64, n as f64 / f64::from(p.frames)))
                    .collect();
                log(&format!("liquid: MPM profile, {} frames: {:.3} ms a frame in dispatches: {}", p.frames, total / f64::from(p.frames), text.join(", ")));
                p.sums = [0.0; 32];
                p.counts = [0; 32];
                p.frames = 0;
            }
        }
        let read = |i: u64| -> u32 { unsafe { std::ptr::read_unaligned(data.add((at + i * 4) as usize).cast::<u32>()) } };
        // the GPU time of the passes, logged every timing_frames() frames (the offline runner's speed comparison)
        if self.stamps.is_some() && frequency > 0 {
            let stamp = |k: u64| -> u64 { unsafe { std::ptr::read_unaligned(data.add((at + MPM_STAMPS_AT + k * 8) as usize).cast::<u64>()) } };
            let (a, b) = (stamp(0), stamp(1));
            if b > a {
                self.timing.0 += (b - a) as f64 * 1000.0 / frequency as f64;
                self.timing.1 += u64::from(self.slot_steps.get(slot).copied().unwrap_or(0));
                self.timing.2 += 1;
            }
            if self.timing.2 >= timing_frames() {
                let (ms, steps, frames) = self.timing;
                let (cpu_ms, cpu_steps) = self.record_cpu;
                log(&format!(
                    "liquid: MPM timing: {:.3} ms GPU a frame over {frames} frames, {:.1} steps a frame, {:.2} us a step (CPU recording {:.2} us a step); {} particle slots, {} blocks",
                    ms / f64::from(frames),
                    steps as f64 / f64::from(frames),
                    if steps > 0 { ms * 1000.0 / steps as f64 } else { 0.0 },
                    if cpu_steps > 0 { cpu_ms * 1000.0 / cpu_steps as f64 } else { 0.0 },
                    read(0).min(MPM_CAPACITY),
                    read(1)
                ));
                self.timing = (0.0, 0, 0);
                self.record_cpu = (0.0, 0);
            }
        }
        self.alive_seen = read(0).min(MPM_CAPACITY);
        let blocks = read(1);
        if self.rehash_hold == 0 {
            if blocks > MPM_BLOCKS && self.blocks_seen <= MPM_BLOCKS {
                log(&format!("liquid: MPM: {blocks} blocks asked, {MPM_BLOCKS} held: the liquid past them has no grid"));
            }
            self.blocks_seen = blocks;
            // the blocks are never given back one by one (the solid each holds is costly to find): half of them taken, the
            // grid is made anew round the particles where they are now
            if blocks > MPM_BLOCKS / 2 {
                self.rehash = true;
            }
        }
        let fastest = f32::from_bits(read(5));
        self.fastest_seen = if fastest.is_finite() { fastest.max(0.0) } else { 0.0 };
        let (died, lost) = (read(6), read(7));
        if lost > self.lost_seen {
            log(&format!("liquid: MPM: {} particles not laid (all {MPM_CAPACITY} slots used)", lost - self.lost_seen));
        }
        self.died_seen = died;
        self.lost_seen = lost;
        // (section 81) what became film
        let (filmed, film_nl) = (read(8), read(9));
        if filmed > self.filmed_seen && self.frames % 60 == 0 {
            log(&format!("liquid: MPM: {filmed} particles became film so far ({:.3} mL)", f64::from(film_nl) * 1e-6));
        }
        self.filmed_seen = filmed;
    }

    /// this frame's blocks: each its speed of sound (10 x the fastest particle or stream, within its range, 5 % a block at
    /// most), its step (CFL), the discs its streams lay (one each time a stream has moved a particle spacing, its particles
    /// the volume waiting: a stream as dense as the rest, its width its own), until the frame's time is covered
    pub fn plan(&mut self, emitters: &[EmitterInput], types: &[LiquidType], frame_dt: f64, kill_height: f32) -> Plan {
        self.frames += 1;
        self.rehash_hold = self.rehash_hold.saturating_sub(1);
        let dx = MPM_DX;
        let ppc = 0.5 * dx;
        let vp = ppc * ppc * ppc;
        if self.origin.is_none() {
            if let Some(e) = emitters.iter().find(|e| e.rate > 0.0) {
                self.origin = Some(e.pos);
            }
        }
        let origin = self.origin.unwrap_or([0.0; 3]);
        let mpm: Vec<&LiquidType> = types.iter().filter(|t| t.mpm).collect();
        let rho = mpm.iter().map(|t| t.density).fold(0.0f32, f32::max).max(1.0);
        let gamma = mpm.iter().map(|t| t.surface_tension).fold(0.0f32, f32::max);
        let mu_inf = mpm.iter().map(|t| t.mu_inf).fold(f32::INFINITY, f32::min);
        let mu_inf = if mu_inf.is_finite() { mu_inf.max(1e-5) } else { 1e-3 };
        let speed_of = |e: &EmitterInput| e.speed + (e.vel[0] * e.vel[0] + e.vel[1] * e.vel[1] + e.vel[2] * e.vel[2]).sqrt();
        let jet = emitters.iter().filter(|e| e.rate > 0.0).fold(0.0f32, |m, e| m.max(speed_of(e)));
        let fast = self.fastest_seen.max(jet);
        let want = (10.0 * fast).clamp(SOUND_LEAST, SOUND_MOST);
        let mut plan = Plan { blocks: Vec::new(), discs: Vec::new(), header: [0u32; 64] };
        let mut left = frame_dt.max(0.0);
        while left > 1e-9 && plan.blocks.len() < MOST_BLOCKS {
            self.sound = want.clamp(self.sound / SOUND_CHANGE, self.sound * SOUND_CHANGE);
            let most = f64::from(CFL * dx / (self.sound + fast.max(0.1)));
            // the frame's rest in blocks no longer than the most (equal ones at its end)
            let blocks_left = (left / (10.0 * most)).ceil().max(1.0);
            let dt = left / (10.0 * blocks_left);
            let span = 10.0 * dt;
            left -= span;
            let mut block = Block {
                dt: dt as f32,
                kappa: rho * self.sound * self.sound,
                gv: mu_inf / (2.0 * dt as f32),
                first_disc: plan.discs.len() as u32,
                discs: 0,
                laid: 0,
            };
            for e in emitters {
                let s = self.streams.entry(e.id).or_default();
                let open = if e.duration > 0.0 { (f64::from(e.duration) - s.elapsed).clamp(0.0, span) } else { span };
                s.elapsed += span;
                if e.rate.is_nan() || e.rate <= 0.0 || e.speed.is_nan() || e.speed <= 0.0 || open <= 0.0 {
                    s.travel = s.travel.min(f64::from(ppc)); // nothing waiting: no discs owed
                    continue;
                }
                s.volume += f64::from(e.rate) * open;
                s.travel += f64::from(e.speed) * span;
                let count = (s.travel / f64::from(ppc)) as u32;
                if count == 0 {
                    continue;
                }
                let len = (e.dir[0] * e.dir[0] + e.dir[1] * e.dir[1] + e.dir[2] * e.dir[2]).sqrt().max(1e-6);
                let dir = [e.dir[0] / len, e.dir[1] / len, e.dir[2] / len];
                let per = s.volume / f64::from(count);
                for k in 0..count {
                    let n = (per / f64::from(vp)).round() as u32;
                    if n == 0 || plan.discs.len() >= MPM_DISCS {
                        continue;
                    }
                    let ahead = INFLOW_CELLS * dx + (s.travel - f64::from(k + 1) * f64::from(ppc)) as f32;
                    let radius = ((n as f32 / std::f32::consts::PI).sqrt() * ppc).max(0.5 * ppc);
                    plan.discs.push(EmitterGpu {
                        pos: [e.pos[0] + dir[0] * ahead, e.pos[1] + dir[1] * ahead, e.pos[2] + dir[2] * ahead],
                        kind: e.kind.max(0) as u32,
                        dir,
                        speed: e.speed,
                        vel: e.vel,
                        radius,
                        cos_spread: 1.0,
                        first: block.laid,
                        count: n,
                        ..EmitterGpu::default()
                    });
                    block.discs += 1;
                    block.laid += n;
                    s.volume -= f64::from(n) * f64::from(vp);
                }
                s.travel -= f64::from(count) * f64::from(ppc);
            }
            plan.blocks.push(block);
        }
        if self.streams.len() > 256 {
            self.streams.clear();
        }
        let h = &mut plan.header;
        h[0] = origin[0].to_bits();
        h[1] = origin[1].to_bits();
        h[2] = origin[2].to_bits();
        h[3] = dx.to_bits();
        h[4] = MPM_CAPACITY;
        h[5] = MPM_BLOCKS;
        h[6] = MPM_HASH;
        h[7] = vp.to_bits();
        h[8] = ppc.to_bits();
        h[9] = rho.to_bits();
        h[10] = gamma.to_bits();
        h[11] = kill_height.to_bits();
        plan
    }

    /// The frame's passes (the root signature, the frame constants, the other SRVs and u17 bound; the caller binds the
    /// layer's emitters back after): the header in, a clear start if asked, then each block: its discs laid, the grid's
    /// blocks (mark, dilate, allocate, the lists, the new blocks' solid), its ten steps; the counters to this slot's readback
    #[allow(clippy::too_many_arguments)]
    pub fn record(
        &mut self,
        list: &ID3D12GraphicsCommandList4,
        pso: &[ID3D12PipelineState],
        signature: &ID3D12CommandSignature,
        plan: &Plan,
        upload: &ID3D12Resource,
        upload_va: u64,
        mpm_at: u64,
        slot: usize,
        slots: usize,
    ) {
        let (Some(buffer), Some(args)) = (self.buffer.clone(), self.args.clone()) else {
            return;
        };
        let started = std::time::Instant::now();
        // LIQUID_PROFILE: a timestamp before each dispatch and one after its barrier
        let profiled = self.profile.as_ref().map(|p| (p.heap.clone(), slot as u32 * PROFILE_STAMPS));
        let timed = std::cell::RefCell::new(Vec::<u8>::new());
        let time = |k: Kernel, body: &dyn Fn()| {
            let Some((heap, base)) = profiled.as_ref() else {
                body();
                return;
            };
            let n = timed.borrow().len() as u32;
            if (n + 1) * 2 > PROFILE_STAMPS {
                body();
                return;
            }
            unsafe { list.EndQuery(heap, D3D12_QUERY_TYPE_TIMESTAMP, base + 2 * n) };
            body();
            unsafe { list.EndQuery(heap, D3D12_QUERY_TYPE_TIMESTAMP, base + 2 * n + 1) };
            timed.borrow_mut().push((k as usize - Kernel::MpmReset as usize) as u8);
        };
        let run = |k: Kernel, groups: u32, step: &[u32; 8]| {
            time(k, &|| unsafe {
                list.SetPipelineState(&pso[k as usize]);
                list.SetComputeRoot32BitConstants(1, 8, step.as_ptr().cast(), 0);
                list.Dispatch(groups.max(1), 1, 1);
                list.ResourceBarrier(&[uav_barrier()]);
            })
        };
        // one group a block of a list: 0 worked, 12 cleared, 24 new
        let blocks = |k: Kernel, at: u64, step: &[u32; 8]| {
            time(k, &|| unsafe {
                list.SetPipelineState(&pso[k as usize]);
                list.SetComputeRoot32BitConstants(1, 8, step.as_ptr().cast(), 0);
                list.ExecuteIndirect(signature, 1, &args, at, None::<&ID3D12Resource>, 0);
                list.ResourceBarrier(&[uav_barrier()]);
            })
        };
        unsafe {
            list.ResourceBarrier(&[transition(&buffer, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_DEST)]);
            list.CopyBufferRegion(&buffer, 0, upload, mpm_at, MPM_HEADER_BYTES);
            list.ResourceBarrier(&[transition(&buffer, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_UNORDERED_ACCESS)]);
        }
        if self.slot_ran.len() < slots {
            self.slot_ran.resize(slots, false);
            self.slot_steps.resize(slots, 0);
        }
        if let Some(h) = self.stamps.as_ref() {
            unsafe { list.EndQuery(h, D3D12_QUERY_TYPE_TIMESTAMP, slot as u32 * 2) };
        }
        let mut step = [0u32; 8];
        if self.reset {
            run(Kernel::MpmReset, MPM_HASH / GROUP, &step);
            self.reset = false;
            self.rehash = false;
            self.laid = 0;
        } else if self.rehash {
            step[4] = 1; // the grid alone
            run(Kernel::MpmReset, MPM_HASH / GROUP, &step);
            log(&format!("liquid: MPM: the grid made anew ({} blocks were taken)", self.blocks_seen));
            self.rehash = false;
            self.rehash_hold = slots as u32 + 2;
            self.blocks_seen = 0;
        }
        let hash_groups = MPM_HASH / GROUP;
        let disc_bytes = std::mem::size_of::<EmitterGpu>() as u64;
        let mut args_state = D3D12_RESOURCE_STATE_COMMON;
        for b in &plan.blocks {
            step = [0, b.dt.to_bits(), b.kappa.to_bits(), b.gv.to_bits(), 0, 0, 0, 0];
            if b.laid > 0 {
                unsafe { list.SetComputeRootShaderResourceView(6, upload_va + mpm_at + MPM_HEADER_BYTES + u64::from(b.first_disc) * disc_bytes) };
                let mut emit = step;
                emit[4] = b.laid;
                emit[5] = b.discs;
                run(Kernel::MpmEmit, b.laid.div_ceil(GROUP), &emit);
                self.laid = self.laid.saturating_add(b.laid).min(MPM_CAPACITY);
            }
            let particle_groups = self.laid.div_ceil(GROUP);
            run(Kernel::MpmEpoch, 1, &step);
            run(Kernel::MpmMark, particle_groups, &step);
            run(Kernel::MpmDilate, hash_groups, &step);
            run(Kernel::MpmAlloc, hash_groups, &step);
            run(Kernel::MpmLists, hash_groups, &step);
            run(Kernel::MpmArgs, 1, &step);
            unsafe {
                list.ResourceBarrier(&[
                    transition(&buffer, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE),
                    transition(&args, args_state, D3D12_RESOURCE_STATE_COPY_DEST),
                ]);
                list.CopyBufferRegion(&args, 0, &buffer, MPM_HEADER_BYTES + 64, 36);
                list.ResourceBarrier(&[
                    transition(&buffer, D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS),
                    transition(&args, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_INDIRECT_ARGUMENT),
                ]);
            }
            args_state = D3D12_RESOURCE_STATE_INDIRECT_ARGUMENT;
            blocks(Kernel::MpmSolid, 24, &step);
            // the cleared list once a block (every field), then each step the worked list's sums and still flags
            let mut whole = step;
            whole[5] = 1;
            blocks(Kernel::MpmClear, 12, &whole);
            for s in 0..10u32 {
                step[0] = s;
                blocks(Kernel::MpmClear, 0, &step);
                run(Kernel::MpmP2G, particle_groups, &step);
                blocks(Kernel::MpmGridVelocity, 0, &step);
                blocks(Kernel::MpmFractionExtend, 0, &step);
                blocks(Kernel::MpmFractionGradient, 0, &step);
                blocks(Kernel::MpmNormals, 0, &step);
                blocks(Kernel::MpmGridForce, 0, &step);
                run(Kernel::MpmG2P, particle_groups, &step);
            }
        }
        if let Some(h) = self.stamps.as_ref() {
            unsafe { list.EndQuery(h, D3D12_QUERY_TYPE_TIMESTAMP, slot as u32 * 2 + 1) };
        }
        let timed = timed.into_inner();
        if let Some(p) = self.profile.as_mut() {
            if !timed.is_empty() {
                let base = slot as u32 * PROFILE_STAMPS;
                unsafe { list.ResolveQueryData(&p.heap, D3D12_QUERY_TYPE_TIMESTAMP, base, timed.len() as u32 * 2, &p.readback, u64::from(base) * 8) };
            }
            p.slot_kernels[slot] = timed;
        }
        self.slot_steps[slot] = plan.blocks.len() as u32 * 10;
        self.record_cpu.0 += started.elapsed().as_secs_f64() * 1000.0;
        self.record_cpu.1 += u64::from(self.slot_steps[slot]);
        if let Some((rb, _)) = self.readback.as_ref() {
            unsafe {
                list.ResourceBarrier(&[transition(&buffer, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE)]);
                list.CopyBufferRegion(rb, slot as u64 * MPM_READBACK_SLOT, &buffer, MPM_HEADER_BYTES, MPM_COUNTER_BYTES);
                list.ResourceBarrier(&[transition(&buffer, D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS)]);
                if let Some(h) = self.stamps.as_ref() {
                    list.ResolveQueryData(h, D3D12_QUERY_TYPE_TIMESTAMP, slot as u32 * 2, 2, rb, slot as u64 * MPM_READBACK_SLOT + MPM_STAMPS_AT);
                }
            }
            self.slot_ran[slot] = true;
        }
    }

    /// LIQUID_DUMP: the counters and the particles copied into the dump buffer (the caller made it, dump_bytes long; read
    /// after the frame's fence)
    pub fn record_dump(&self, list: &ID3D12GraphicsCommandList4) {
        let (Some(buffer), Some((d, _))) = (self.buffer.as_ref(), self.dump.as_ref()) else {
            return;
        };
        unsafe {
            list.ResourceBarrier(&[transition(buffer, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE)]);
            list.CopyBufferRegion(d, 0, buffer, MPM_HEADER_BYTES, dump_bytes());
            list.ResourceBarrier(&[transition(buffer, D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS)]);
        }
    }

    /// the dumped particles as the layers' records (DUMP_FLOATS each: position, state 1 (a free particle: drawn as one),
    /// mass, 0s, velocity, Info's low 16 bits, 0s, then [16] 1 for held at a wall); how many were written
    pub fn dump(&self, out: &mut [f32]) -> usize {
        let Some((_, data)) = self.dump.as_ref() else {
            return 0;
        };
        let word = |at: u64| -> u32 { unsafe { std::ptr::read_unaligned(data.add(at as usize).cast::<u32>()) } };
        let alive = u64::from(word(0).min(MPM_CAPACITY));
        let mut n = 0usize;
        for i in 0..alive {
            let at = MPM_COUNTER_BYTES + i * PARTICLE_BYTES;
            let info = word(at + 12);
            let state = (info >> 4) & 3;
            if state == 0 {
                continue; // gone
            }
            if (n + 1) * DUMP_FLOATS > out.len() {
                break;
            }
            let q = &mut out[n * DUMP_FLOATS..(n + 1) * DUMP_FLOATS];
            q.fill(0.0);
            for k in 0..3u64 {
                q[k as usize] = f32::from_bits(word(at + k * 4));
                q[10 + k as usize] = f32::from_bits(word(at + 16 + k * 4));
            }
            q[3] = 1.0;
            q[4] = f32::from_bits(word(at + 28));
            q[13] = (info & 0xFFFF) as f32;
            q[15] = f32::from_bits(word(at + 148)); // its distance to the solid as the grid sees it (m)
            q[16] = if state == 3 { 1.0 } else { 0.0 };
            n += 1;
        }
        n
    }
}
