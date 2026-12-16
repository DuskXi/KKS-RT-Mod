//! AMPM in the game (design section 85): the adaptive MPM (ampm.rs, native/LiquidAmpm.hlsl) on a compute queue and a
//! thread of its own, in parallel with the bridge's frame (2026-11-13: only in parallel, a little lag in the
//! liquid's time is the price; in series it would slow the whole frame).
//!
//! The worker advances the liquid in chunks: each chunk covers the game time gone by since the last (at most MAX_LAG;
//! what it cannot do in that is dropped, the liquid's time falls behind), its substeps by the reference's step rule
//! (06: dt = min(cfl h / max(1.25 v, v_floor), courant h / c, 1/30)). It ends with a snapshot: the particles in the world
//! and the tiles that want solid bricks. The bridge's frame (System::record, with its acceleration structure) builds those
//! bricks and draws the last finished snapshot's particles on the liquid's surface; the next chunks read the bricks.
//!
//! Nothing waits on the render thread: it only signals its fence each frame and asks completed values. Three snapshots
//! and two brick buffers, each with the fence value until which the other side uses it.

use std::collections::HashMap;
use std::sync::{Arc, Condvar, Mutex};

use windows::core::PCWSTR;
use windows::Win32::Foundation::CloseHandle;
use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::System::Threading::{CreateEventW, WaitForSingleObject, INFINITE};

use kks_ampm_ctl::{flat_tiles, resample, resample_local, Controller, Particles as CtlParticles, RelayoutClock, ResampleParams, TileLayout, WorkModel};

use crate::ampm::{make_pipelines, Ampm, Material, Params, Pipelines, RECORD_FLOATS};
use crate::state::{log, EmitterInput, LiquidType};

// (2026-12-06) the neural MPM in AMPM's place (LIQUID_AMPM_NEURAL): its worker behind the same exchange
#[path = "neural_rt.rs"]
mod neural;

/// the snapshots: the newest (its chunk may still run), the one before (finished: drawn while the newest runs), one the
/// bridge may hold, one to write
pub const SNAPS: usize = 4;
pub const BRICKS: usize = 2;
/// (2026-11-17) the bridge's mark on AMPM's leftovers (LiquidAmpmBridge.hlsli LiquidAmpmLeftovers): its words from byte 256,
/// two retry lists of LEFT_RETRY_CAP entries (32 bytes) from byte 1024
pub const LEFT_RETRY_CAP: u32 = 512;
pub const LEFT_MARK_BYTES: u64 = 1024 + 2 * LEFT_RETRY_CAP as u64 * 32;
/// the box round the liquid: tiles a side (of 4 cells of h0)
const TILES: i32 = 96;
pub const H0: f64 = 0.002;

/// (2026-11-18, the flattening) the surface tension on the grid in the game (LIQUID_AMPM_CSSG=1; off until its regression is
/// through): the engine's Params::css_grid, and the solid bricks' contact cosine then the angle's own (young_calibration)
pub fn css_grid() -> bool {
    std::env::var("LIQUID_AMPM_CSSG").is_ok_and(|v| v.trim() == "1")
}

/// The bricks' contact layer calibration (scale, offset): the reference's for its particle-sampled layer, none on the grid
pub fn young_calibration() -> (f32, f32) {
    if css_grid() {
        (1.0, 0.0)
    } else {
        (0.893, 0.07)
    }
}
/// most game time a chunk catches up (the rest is dropped: the liquid's time falls behind)
const MAX_LAG: f64 = 0.1;
/// most substeps a chunk (its command list)
const MAX_SUB: u32 = 48;
const CAPACITY: u32 = 69632;
/// (2026-11-18, the store full) the share of the store past which the fine particles in coarser tiles are merged (CtlJob::
/// crowded): the jets' room until the next relayout lands (a finish's 38 mL/s at ~1 uL a particle fills 3800 a 100 ms)
const ROOM: f64 = 0.6;
/// levels: 2, 4, 8, 16 mm (the pour's K 3)
pub const LEVELS: i32 = 3;
/// the controller's particle budget (the pour's 60k; our capacity 1.6 times it plus slack, as the pour's engine)
pub const BUDGET: f64 = 40_000.0;
/// particle steps a second of this engine (a first guess: the clock calibrates the per-substep cost from the chunks'
/// measured GPU time; the pour's 7e7 was the laptop 4090 on CUDA) and the real-time target (the pour's)
pub const THROUGHPUT: f64 = 3.0e7;
pub const REALTIME: f64 = 1.2;
/// every so many relayouts the full resample (consolidation, dust), the others resample_local (the pour's 10)
pub const CONSOLIDATE_EVERY: u32 = 10;
const POOL_BLOCKS: u32 = 4096;
/// (2026-11-13: 16384 ran out at 14 mL in the game, 18980 asked for; doubled again beside the blocks by level, +128 MB of
/// bricks for the two buffers, a stopgap)
pub const MAX_REQUESTS: u32 = 65535; // one thread group a request: at most 65535 in a dispatch's dimension (65536 was dropped: the bricks left cleared, every particle held)
/// how far the solid bricks' rays look (m): the coarsest level's stencil and wall band, 2.5 h_K (16 mm at K 3); nearer
/// than that the distance is exact, farther a point reads `reach` (a coarse node with a short reach saw every point
/// without a hit inside its wall band, and nodes deep under an open floor as free space)
pub const BRICK_REACH: f32 = (2.5 * H0 * (1u32 << LEVELS) as f64) as f32;

/// what a chunk reports (read back at the next)
#[derive(Clone, Copy, Debug, Default)]
pub struct Stats {
    pub particles: u32,
    pub substeps: u32,
    pub dt: f32,
    pub vmax: f32,
    pub sim_time: f64,
    pub behind: f64,
    pub chunk_ms: f64,
    pub blocks: u32,
    pub pool_overflow: u32,
    pub killed: u32,
    pub chunks: u64,
    /// the lowest particle of the last snapshot (world height; gravity down -y)
    pub lowest: f32,
    /// the liquid's volume in the last snapshot (m3)
    pub volume: f64,
    /// the relayouts' round trips so far (0 while the clock foresees each relayout: its data come with a chunk)
    pub relayout_trips: u32,
    /// the tiles the last snapshot asked solid bricks for
    pub requests: u32,
    /// particle steps held for want of solid data (a tile without a brick: not in the request the bricks answer): total
    pub held: u32,
    /// advection steps that pushed a particle out of a solid, those of them squeezed (the way out along the normal ended
    /// in another solid or unknown space), the longest run of steps in a row one particle was pushed, the particles whose
    /// run passed 16 steps: totals
    pub pushed: u32,
    pub squeezed: u32,
    pub push_run: u32,
    pub push_long: u32,
    /// how many times the worker took newly built bricks
    pub bricks_taken: u32,
    /// (2026-11-17) the solid bricks' age at the last chunk's middle (s): what SolidPhiV moves the solid on by
    pub solid_lag: f32,
    /// (2026-11-17, diagnostics) the fastest solid surface a node near it took so far (m/s), the chunk one first passed 3 m/s
    pub wall_speed: f32,
    pub wall_fast_chunk: u32,
    /// (2026-11-17, diagnostics) the solve's true nodes under 1 % of a full node's mass so far (node-substeps), the largest
    /// |x| it gave them and |v| after its finish (m/s)
    pub sparse_nodes: u32,
    /// (2026-11-17) the nodes made slaves so far (node-substeps)
    pub slaves: u32,
    /// (2026-11-17) the liquid gone past the box's faces so far (mL), the box's moves to keep the liquid inside
    pub gone_ml: f64,
    /// (2026-11-18, the ledger) what the jets poured by the game's clock so far (mL; from each jet's first frame, the time
    /// before the engine was there to take it too), what of it waits in the streams (owed, mL), what was laid outside the
    /// box (its margin: never particles, mL). poured = in AMPM + gone + handed on as film + owed + outside (+ the streams'
    /// remainders under a disc)
    pub poured_ml: f64,
    pub owed_ml: f64,
    pub outside_ml: f64,
    /// (2026-11-18, the ledger) what found the particle store full (CAPACITY: 69632, some 70 mL at 1 uL a particle) and
    /// was never laid (mL): the finish repro's four jets poured 113 mL, 30 mL of it so, unaccounted till now
    pub full_ml: f64,
    /// (2026-11-17) the liquid past the box's faces on a surface, slow, handed to the bridge as film so far (mL)
    pub film_ml: f64,
    /// (2026-11-17, diagnostics) true nodes of 1 - 5 % of a full node's mass so far: node-steps, |x| at most, |Vfin - x| at
    /// most (the finish's residual over the mass); heavier nodes' |Vfin - x| at most (m/s)
    pub light: [f32; 4],
    /// (2026-11-17) the slaves' gradient terms so far (axis-steps): kept, dropped to keep a neighbour's mass positive
    pub slave_grad: [u32; 2],
    /// (2026-11-17) the lost that was flung (mL); of the handed on, the part off a surface (it falls to one, mL)
    pub gone_why_ml: [f64; 2],
    pub box_moves: u32,
    /// (2026-11-17) isolated sparse nodes left their own (no root within reach) so far (node-substeps)
    pub slaves_left: u32,
    pub sparse_x: f32,
    pub sparse_v: f32,
    /// the bridge's side: frames that asked for a snapshot, those that drew one (and could build bricks from it), the
    /// brick builds recorded
    pub frames: u64,
    pub frames_drawn: u64,
    pub bricks_built: u64,
}

/// the GPU resources both sides use
pub struct Exchange {
    pub snaps: [ID3D12Resource; SNAPS],
    pub bricks: [ID3D12Resource; BRICKS],
    /// (2026-11-17) the bridge's mark on the leftovers (LEFT_MARK_BYTES; the bridge's queue alone uses it)
    pub left_mark: ID3D12Resource,
    /// the bricks' map in float4 quads (the clear's threads)
    pub map_quads: u32,
    pub max_requests: u32,
    pub capacity: u32,
}

#[derive(Default)]
struct Shared {
    // render -> worker
    tick: u64,
    time: f64,
    frame_dt: f64,
    emitters: Vec<EmitterInput>,
    types: Vec<LiquidType>,
    kill_height: f32,
    gravity: f32,
    clear: bool,
    /// (2026-11-18, the ledger) each MPM jet's game time poured since the worker last took it (frame by frame, as the
    /// render thread sees the jet), with its last input: the jets pour by the frames' clock, not by when the worker looks.
    /// Looking at the worker's ticks lost a jet's time between its last tick and its end (ampm_body paced: 1.73 of 2 mL
    /// poured) and the time before the engine was there to take it (a fresh process' ledge check: 9.27 of 12 mL)
    pour: HashMap<i32, (EmitterInput, f64)>,
    /// (2026-11-18, lq_reset) with the clear: the worker's seed, jet widths and once-only logs as a new worker's
    reset: bool,
    stop: bool,
    /// (buffer, the bridge's value once built, the snapshot they were built from)
    /// (buffer, the bridge's fence value that built it, the snapshot it answers, the frame's game time it was traced at)
    bricks_ready: Option<(usize, u64, u64, f64)>,
    snap_busy: [u64; SNAPS],
    // worker -> render
    /// each snapshot's time (the game's clock, as the chunk that wrote it ended)
    snap_time: [f64; SNAPS],
    exchange: Option<Arc<Exchange>>,
    latest: Option<(usize, u64)>,
    /// the snapshot before the newest: finished once the newest's chunk started (chunks run in order)
    prev: Option<(usize, u64)>,
    bricks_busy: [u64; BRICKS],
    bricks_adopted: Option<usize>,
    stats: Stats,
    /// (2026-12-14, the neural engine) render -> worker: the drops the films gathered (x y z, the world; the volume), for
    /// the network to take; worker -> render: the network's particle volume (0: not known yet), a drop's size
    pub(crate) film_drops: Vec<[f32; 4]>,
    pub(crate) particle_volume: f32,
    failed: bool,
}

pub struct AmpmRuntime {
    shared: Arc<(Mutex<Shared>, Condvar)>,
    thread: Option<std::thread::JoinHandle<()>>,
    /// AMPM's chunks
    pub fence: ID3D12Fence,
    /// the bridge's frames (signalled at each frame's start: the frames before it are done)
    pub bridge_fence: ID3D12Fence,
    bridge_value: u64,
    built_from: u64,
    /// this thread's counts: frames that asked for a snapshot, those that got one, brick builds recorded
    frames: u64,
    drawn: u64,
    built: u64,
    /// the time of the snapshot the last take_snapshot gave (the surface moves its particles on to the frame's time)
    taken_time: f64,
    /// the snapshot drawn last (its slot, its value, its exchange): kept from the worker (snap_busy at the maximum) and drawn again
    /// while neither of the two newest is done
    last: Option<(usize, u64, Arc<Exchange>)>,
    neural: bool,
}

/// D3D12 objects are free-threaded
struct Sendable<T>(T);
// SAFETY: only D3D12 objects go in
unsafe impl<T> Send for Sendable<T> {}
impl<T> Sendable<T> {
    fn into_inner(self) -> T {
        self.0
    }
}

fn wait_fence(fence: &ID3D12Fence, value: u64) {
    unsafe {
        if fence.GetCompletedValue() >= value {
            return;
        }
        if let Ok(event) = CreateEventW(None, false, false, PCWSTR::null()) {
            if fence.SetEventOnCompletion(value, event).is_ok() {
                WaitForSingleObject(event, INFINITE);
            }
            let _ = CloseHandle(event);
        }
    }
}

impl AmpmRuntime {
    /// The fences and the worker (it makes its queue and pipelines at once; the engine at the first emission)
    pub fn start(dev: &ID3D12Device5) -> Option<AmpmRuntime> {
        let fence: ID3D12Fence = unsafe { dev.CreateFence(0, D3D12_FENCE_FLAG_NONE) }.ok()?;
        let bridge_fence: ID3D12Fence = unsafe { dev.CreateFence(0, D3D12_FENCE_FLAG_NONE) }.ok()?;
        let shared = Arc::new((Mutex::new(Shared::default()), Condvar::new()));
        let job = Sendable((dev.clone(), fence.clone(), bridge_fence.clone(), shared.clone()));
        // (2026-12-06) LIQUID_AMPM_NEURAL=1 (or host:port): the neural MPM's process moves the liquid (neural_rt.rs), not
        // AMPM's engine; the rest - the exchange, the snapshots drawn - as AMPM's
        let neural = std::env::var("LIQUID_AMPM_NEURAL").ok().map(|v| v.trim().to_string()).filter(|v| !v.is_empty() && v != "0");
        let is_neural = neural.is_some();
        let thread = std::thread::Builder::new()
            .name("kks_liquid ampm".into())
            .spawn(move || {
                let (dev, fence, bridge, shared) = job.into_inner();
                match neural {
                    Some(addr) => neural::worker(dev, fence, bridge, shared, addr),
                    None => worker(dev, fence, bridge, shared),
                }
            })
            .ok()?;
        log("liquid: AMPM (adaptive MPM) started on a compute queue of its own");
        Some(AmpmRuntime { shared, thread: Some(thread), fence, bridge_fence, bridge_value: 0, built_from: 0, frames: 0, drawn: 0, built: 0, taken_time: 0.0, last: None, neural: is_neural })
    }

    /// The neural engine's particle volume once its first answer came (None: AMPM's engine, or no answer yet): the films'
    /// drops are made that big and go back to the network (hand_drops), not to the bridge's own particles
    pub fn neural_volume(&self) -> Option<f32> {
        if !self.neural {
            return None;
        }
        self.shared.0.lock().ok().map(|s| s.particle_volume).filter(|v| *v > 0.0)
    }

    pub fn hand_drops(&self, drops: &[[f32; 4]]) {
        if let Ok(mut s) = self.shared.0.lock() {
            if s.film_drops.len() < 4096 {
                s.film_drops.extend_from_slice(drops);
            }
        }
    }

    /// At the frame's start, before its commands: the frames before it done when this value is
    pub fn frame_begin(&mut self, queue: &ID3D12CommandQueue) {
        self.bridge_value += 1;
        let _ = unsafe { queue.Signal(&self.bridge_fence, self.bridge_value) };
    }

    /// This frame's inputs for the worker
    pub fn submit(&self, time: f64, frame_dt: f64, emitters: &[EmitterInput], types: &[LiquidType], kill_height: f32, gravity: f32, clear: bool, reset: bool) {
        let (m, cv) = &*self.shared;
        if let Ok(mut s) = m.lock() {
            s.tick += 1;
            s.time = time;
            s.frame_dt = frame_dt;
            s.emitters = emitters.to_vec();
            s.types = types.to_vec();
            s.kill_height = kill_height;
            s.gravity = gravity;
            s.clear |= clear || reset;
            s.reset |= reset;
            if clear || reset {
                s.pour.clear();
            }
            let dt = frame_dt.clamp(0.0, 1.0);
            for e in emitters.iter().filter(|e| e.rate > 0.0 && e.speed > 0.0) {
                let p = s.pour.entry(e.id).or_insert((*e, 0.0));
                p.0 = *e;
                p.1 += dt;
            }
            cv.notify_one();
        }
    }

    /// The newest finished snapshot for this frame (marked busy until the frame is done; the bridge's queue waits on its
    /// value, already reached): the newest one once its chunk is done, else the one before it. (2026-11-13, the first game
    /// run: with the newest alone, a frame whose record met the chunk still running - most frames in the game, its chunk
    /// as long as a frame - drew no liquid and built no bricks; the liquid went through her body unseen)
    /// Neither done (the worker two chunks ahead, as often while she moves): the one drawn last again, moved on by its velocity
    /// like any (2026-11-14, the game's finish with the thrusting loop: a quarter of the frames drew no AMPM liquid at all -
    /// 109 of 134 - and the white streaks on her belly blinked out in the bursts). That one stays kept from the worker until a
    /// newer one is drawn; with the newest and the one before, it leaves the worker one of the four slots
    pub fn take_snapshot(&mut self, queue: &ID3D12CommandQueue) -> Option<(Arc<Exchange>, usize, u64)> {
        self.frames += 1;
        let done = unsafe { self.fence.GetCompletedValue() };
        let (m, _) = &*self.shared;
        let mut s = m.lock().ok()?;
        let x = s.exchange.clone()?;
        // a new engine (the exchange made again): the old one's kept slot free
        let stale = self.last.as_ref().filter(|(_, _, lx)| !Arc::ptr_eq(lx, &x)).map(|(lj, _, _)| *lj);
        if let Some(lj) = stale {
            s.snap_busy[lj] = 0;
            self.last = None;
        }
        let newer = [s.latest, s.prev].into_iter().flatten().find(|&(_, v)| done >= v);
        let (j, v) = match (newer, self.last.as_ref()) {
            (Some(n), _) => n,
            (None, Some((lj, lv, lx))) if Arc::ptr_eq(lx, &x) => (*lj, *lv),
            _ => return None,
        };
        // the one kept so far let go (busy until this frame is done) when another is drawn
        if let Some((lj, _, lx)) = self.last.as_ref() {
            if *lj != j && Arc::ptr_eq(lx, &x) {
                s.snap_busy[*lj] = self.bridge_value + 1;
            }
        }
        s.snap_busy[j] = u64::MAX;
        self.last = Some((j, v, x.clone()));
        self.taken_time = s.snap_time[j];
        drop(s);
        let _ = unsafe { queue.Wait(&self.fence, v) };
        self.drawn += 1;
        Some((x, j, v))
    }

    /// A brick buffer to build this frame from snapshot `from`, if there are new requests and one is free.
    /// At most one published set waits to be taken: a frame builds only once the worker has taken the last one.
    /// (2026-11-13, in the game: a frame built bricks every frame and each publish replaced the one before, so the worker
    /// only ever saw the newest - submitted a moment earlier, its frame not done - and could take none at all. The jet was
    /// held for its bricks and never let out: 96 builds, 0 taken. Each wasted build traced 14 rays from 125 points of every
    /// requested tile, so the throttle gives that GPU time back too. The paced checks never saw it: there the frame waits
    /// for the GPU, so the fence had always caught up by the next build)
    pub fn brick_target(&mut self, from: u64) -> Option<usize> {
        if from == self.built_from {
            return None;
        }
        let done = unsafe { self.fence.GetCompletedValue() };
        let (m, _) = &*self.shared;
        let s = m.lock().ok()?;
        if s.bricks_ready.map(|r| r.0).is_some_and(|b| Some(b) != s.bricks_adopted) {
            return None; // one is published and not taken yet
        }
        // the worker's own buffer, and one an AMPM list in flight still binds, stay as they are
        (0..BRICKS).find(|&b| Some(b) != s.bricks_adopted && s.bricks_busy[b] <= done)
    }

    /// The bricks of buffer `b` were recorded in this frame from snapshot `from`: the worker takes them once the frame is done
    pub fn bricks_built(&mut self, b: usize, from: u64) {
        self.built_from = from;
        self.built += 1;
        let (m, _) = &*self.shared;
        if let Ok(mut s) = m.lock() {
            s.bricks_ready = Some((b, self.bridge_value + 1, from, s.time));
        }
    }

    pub fn stats(&self) -> Stats {
        let mut st = self.shared.0.lock().map(|s| s.stats).unwrap_or_default();
        st.frames = self.frames;
        st.frames_drawn = self.drawn;
        st.bricks_built = self.built;
        st
    }

    pub fn failed(&self) -> bool {
        self.shared.0.lock().map(|s| s.failed).unwrap_or(true)
    }

    /// Particles alive as last read back (the liquid's surface keeps drawing them)
    /// The game time of the snapshot the last take_snapshot gave
    pub fn snapshot_time(&self) -> f64 {
        self.taken_time
    }

    pub fn particles(&self) -> u32 {
        self.stats().particles
    }
}

impl Drop for AmpmRuntime {
    fn drop(&mut self) {
        if let Ok(mut s) = self.shared.0.lock() {
            s.stop = true;
            self.shared.1.notify_one();
        }
        if let Some(t) = self.thread.take() {
            let _ = t.join();
        }
    }
}

// ---------------------------------------------------------------- the worker
#[derive(Default)]
struct Stream {
    elapsed: f64,
    volume: f64,
    travel: f64,
    /// the chunk it was last given in, the chunk it last let liquid out in
    seen: u64,
    ran: u64,
    /// its path has bricks: the snapshot its seeds first went into (bricks built from it or a later one let it flow)
    waiting: Option<u64>,
    cleared: bool,
    /// seconds of its flow held back while its bricks were on their way: let out after it, from its last place
    owed: f64,
    last: Option<EmitterInput>,
}

/// what lets a stream flow: this chunk, the snapshot it writes (its value), the snapshot the bricks in use came from
#[derive(Clone, Copy)]
struct Gate {
    chunk: u64,
    snap_next: u64,
    bricks_from: u64,
}

/// (the ledger) the volume of particle records (m3: V0 (1 + its share), as the records carry it)
fn record_volume(recs: &[[f32; RECORD_FLOATS]]) -> f64 {
    recs.iter().map(|r| f64::from(r[16]) * (1.0 + f64::from(r[15]))).sum()
}

/// a deterministic jitter in [-1, 1)
fn jitter(seed: u32) -> f32 {
    let h = crate::gpu::pcg(seed);
    (h >> 8) as f32 / (1u32 << 23) as f32 - 1.0
}

/// the particles the MPM liquids' emitters lay over `span` seconds (domain coordinates): discs across the jet, a particle
/// spacing apart along it (as the particle layers' MPM did, section 75), jittered by 0.3 of a spacing (the reference's)
/// `span`: the game time the emitters' volume is for; `reach`: the time the chunk moves the liquid on (a jet laid farther
/// than that would start past what the chunk simulates: after a stall, through a floor). The volume past the reach waits
/// in the stream for the next chunks.
/// A new stream (or one back after a gap) flows only once the bricks in use came from a snapshot that seeded its path
/// (2026-11-13: a jet's first particles flew two chunks with no solid under them, through a body 15 cm below the nozzle);
/// the time held back is let out after the stream, from its last place.
/// `acct`: the volume (m3) the game poured over the span, and what was laid outside the box (the ledger's)
#[allow(clippy::too_many_arguments)]
/// `pour`: each jet's game time poured since the last chunk took it (the frames' clock: AmpmRuntime::submit), with its last
/// input - taken whole (a jet gone since still lets out the time it poured); `span` the chunk's own game time (how far the
/// jets' heads move on)
fn emit(e: &Ampm, streams: &mut HashMap<i32, Stream>, pour: &mut HashMap<i32, (EmitterInput, f64)>, types: &[LiquidType], span: f64, reach: f64, seed: &mut u32, gate: Gate, acct: &mut [f64; 2], room: usize) -> Vec<[f32; RECORD_FLOATS]> {
    let ppc = 0.5 * e.p.h0;
    let mut out = Vec::new();
    let mut runs: Vec<(i32, EmitterInput, f64)> = Vec::new();
    // (2026-11-18) the jets' rate in the liquid's own time (see the runs below); LIQUID_AMPM_EMIT_SIM=0: the game's span
    let sim_rate = !std::env::var("LIQUID_AMPM_EMIT_SIM").is_ok_and(|v| v == "0");
    let mut ids: Vec<i32> = pour.keys().copied().collect();
    ids.sort_unstable(); // a fixed order (the jitter's seed)
    for id in ids {
        let Some((em, secs)) = pour.remove(&id) else { continue };
        let em = &em;
        let kind = em.kind.clamp(0, types.len() as i32 - 1) as usize;
        if types.is_empty() || !types[kind].mpm {
            continue;
        }
        let s = streams.entry(em.id).or_default();
        // back after a chunk or more without it: where it points now has no bricks yet
        if s.seen + 1 < gate.chunk {
            s.cleared = false;
            s.waiting = None;
        }
        s.seen = gate.chunk;
        s.last = Some(*em);
        let open = if em.duration > 0.0 { (f64::from(em.duration) - s.elapsed).clamp(0.0, secs) } else { secs };
        s.elapsed += secs;
        if !(em.rate > 0.0) || !(em.speed > 0.0) || open <= 0.0 {
            s.travel = s.travel.min(ppc);
            continue;
        }
        // what the game poured over the span (the ledger's), wherever it goes from here (laid, held back, owed)
        acct[0] += open * f64::from(em.rate);
        if !s.cleared {
            let w = *s.waiting.get_or_insert(gate.snap_next);
            s.cleared = gate.bricks_from >= w;
        }
        if !s.cleared {
            s.owed += open;
            s.travel = 0.0;
            continue;
        }
        s.ran = gate.chunk;
        // ours (2026-11-18, the start-of-job blow-up): the flow for the time the chunk moves the liquid, the rest owed. Behind
        // the game (48 substeps of 0.65 ms for a 50 - 70 ms frame) a jet poured the game's span into the chunk's reach - 2
        // to 4 times its rate in the liquid's own time, a jet that much thicker at the nozzle: the repro (the first relayout
        // landing at once, four checks at a time) blew up 17 of 28 runs, 4 of 28 at the rate. The volume is not lost: the
        // owed time is let out after the stream, from its last place (as a held-back stream's). LIQUID_AMPM_EMIT_SIM=0: as
        // before (diagnostics)
        let open = if sim_rate && reach > 0.0 && open > reach {
            s.owed += open - reach;
            reach
        } else {
            open
        };
        runs.push((em.id, *em, open));
    }
    // the time held back, after the stream's own flow (it stopped, or is gone), from its last place
    for (&id, s) in streams.iter_mut() {
        if s.owed <= 0.0 || s.ran == gate.chunk {
            continue;
        }
        if !s.cleared {
            if let Some(w) = s.waiting {
                s.cleared = gate.bricks_from >= w;
            }
        }
        let Some(last) = s.last else { continue };
        if !s.cleared {
            continue;
        }
        let take = s.owed.min(if sim_rate && reach > 0.0 { span.min(reach) } else { span });
        s.owed -= take;
        s.ran = gate.chunk;
        runs.push((id, last, take));
    }
    // (2026-11-18, the store full) what the store has room for this chunk (`room` particles of the jets' lattice volume): a
    // run past it lays what fits and owes the rest (let out after it, from its last place, as the store makes room - the
    // crowded relayout merges)
    let vp = ppc * ppc * ppc;
    let mut room_volume = room as f64 * vp;
    for (id, em, open) in runs {
        if let Some(s) = streams.get_mut(&id) {
            let rate = f64::from(em.rate);
            let fit = if rate > 0.0 && open * rate > room_volume { (room_volume / rate).max(0.0) } else { open };
            if fit < open {
                s.owed += open - fit;
            }
            room_volume -= fit * rate;
            acct[1] += lay(e, s, &em, types, fit, span, reach, seed, &mut out);
        }
    }
    if streams.len() > 256 {
        streams.retain(|_, s| s.owed > 0.0);
    }
    out
}

/// One stream's discs for `open` seconds of its flow (the chunk moves the liquid `span` on, at most `reach`)
#[allow(clippy::too_many_arguments)]
/// Returns the volume (m3) laid outside the box (its margin): never particles
fn lay(e: &Ampm, s: &mut Stream, em: &EmitterInput, types: &[LiquidType], open: f64, span: f64, reach: f64, seed: &mut u32, out: &mut Vec<[f32; RECORD_FLOATS]>) -> f64 {
    let h0 = e.p.h0;
    let ppc = 0.5 * h0;
    let vp = ppc * ppc * ppc;
    let origin = e.p.origin;
    let kind = em.kind.clamp(0, types.len() as i32 - 1) as usize;
    {
        s.volume += f64::from(em.rate) * open;
        s.travel += f64::from(em.speed) * span.min(reach.max(0.0));
        let count = (s.travel / ppc) as u32;
        if count == 0 {
            return 0.0;
        }
        let len = (em.dir[0] * em.dir[0] + em.dir[1] * em.dir[1] + em.dir[2] * em.dir[2]).sqrt().max(1e-6);
        let dir = [em.dir[0] / len, em.dir[1] / len, em.dir[2] / len];
        // two directions across the jet
        let a = if dir[0].abs() < 0.9 { [1.0, 0.0, 0.0] } else { [0.0, 1.0, 0.0] };
        let mut u = [a[1] * dir[2] - a[2] * dir[1], a[2] * dir[0] - a[0] * dir[2], a[0] * dir[1] - a[1] * dir[0]];
        let ul = (u[0] * u[0] + u[1] * u[1] + u[2] * u[2]).sqrt();
        u = [u[0] / ul, u[1] / ul, u[2] / ul];
        let w = [dir[1] * u[2] - dir[2] * u[1], dir[2] * u[0] - dir[0] * u[2], dir[0] * u[1] - dir[1] * u[0]];
        let per = s.volume / f64::from(count);
        let mut outside = 0.0f64;
        let thin = types[kind].yield_stress <= 0.0 && types[kind].shear_modulus <= 0.0;
        for k in 0..count {
            let n = (per / vp).round() as i32;
            if n <= 0 {
                continue;
            }
            // the disc's lattice points nearest the jet's axis, n of them
            let m = ((n as f64).sqrt().ceil() as i32 / 2 + 2).max(1);
            let mut pts: Vec<(f32, i32, i32)> = Vec::new();
            for i in -m..=m {
                for j in -m..=m {
                    pts.push(((i * i + j * j) as f32, i, j));
                }
            }
            pts.sort_by(|p, q| p.0.partial_cmp(&q.0).unwrap());
            let ahead = h0 + (s.travel - f64::from(k + 1) * ppc);
            for &(_, i, j) in pts.iter().take(n as usize) {
                *seed = seed.wrapping_add(3);
                let ji = 0.3 * jitter(*seed);
                let jj = 0.3 * jitter(seed.wrapping_add(1));
                let jk = 0.3 * jitter(seed.wrapping_add(2));
                let off_u = (i as f32 + ji) * ppc as f32;
                let off_w = (j as f32 + jj) * ppc as f32;
                let off_d = ahead as f32 + jk * ppc as f32;
                let world = [
                    em.pos[0] + dir[0] * off_d + u[0] * off_u + w[0] * off_w,
                    em.pos[1] + dir[1] * off_d + u[1] * off_u + w[1] * off_w,
                    em.pos[2] + dir[2] * off_d + u[2] * off_u + w[2] * off_w,
                ];
                let x = [(world[0] as f64 - origin[0]) as f32, (world[1] as f64 - origin[1]) as f32, (world[2] as f64 - origin[2]) as f32];
                let margin = (2.0 * h0) as f32;
                if (0..3).any(|a| x[a] < margin || x[a] > e.hi[a] as f32 - margin) {
                    outside += vp;
                    continue;
                }
                let v = [dir[0] * em.speed + em.vel[0], dir[1] * em.speed + em.vel[1], dir[2] * em.speed + em.vel[2]];
                let mut r = e.fresh_record(x, v, 0, 0.0, kind as i32);
                if thin {
                    r[41] = 0.0; // no gel in the thin first fraction
                }
                out.push(r);
            }
            s.volume -= f64::from(n) * vp;
        }
        s.travel -= f64::from(count) * ppc;
        outside
    }
}

// ---------------------------------------------------------------- the layout controller's side
/// The controller's plan for a relayout, worked out on a thread of its own beside the worker: it is CPU work over every
/// tile (at 96^3 tiles 25 - 45 ms, the first one with its full floor search ~180 ms). Done in line, the AMPM queue sat
/// idle meanwhile and the clock took that time off the physics' budget (levels two or three coarser than the work allows)
struct CtlJob {
    v: Vec<f32>,
    vm: Vec<f32>,
    ntile: Vec<f32>,
    n_particles: usize,
    /// (2026-11-18, the store full) the particles past ROOM of the store: this plan keeps no fine particles in coarser
    /// tiles (the controller's keep_fine off) - the resample merges them into their tile's level, mass, momentum and volume
    /// as they were, and the store has room for the jets again
    crowded: bool,
    prev: Vec<i32>,
    /// Some: set these pins first (None in it: no pins any more)
    pins: Option<Option<Vec<i32>>>,
    budget: f64,
    w_sub: f64,
    misplaced: u32,
    /// (2026-11-14) the particles within a cell of a solid per tile: the wall films the controller refines
    walls: Vec<f32>,
    /// (2026-11-14) the tiles the liquid reaches before the layout after this one lands (1 liquid, 2 a wall film)
    reach: Vec<f32>,
}

struct CtlResult {
    lev: Vec<i32>,
    keep: Option<Vec<bool>>,
    flat: Vec<i32>,
    misplaced: u32,
    ms: f64,
}

/// the controller's thread: it owns the controller (its state carries over between plans) and ends when the worker
/// drops its end of the channels
/// (2026-11-18, the blow-up on a busy card) One level everywhere, the one the plan gives most of the liquid's particles,
/// unless LIQUID_AMPM_UNIFORM=0 (2026-11-18: the one level for now - the game must not blow up; its cost:
/// without the fine tiles where a jet lands ampm_body's 2 mL ran over the box's edge 3 times in 12, 0 in 12 with them;
/// the cure meant to replace it is the reference's free flight for the jets, not ported yet). Where levels meet, sparse liquid on the coarse
/// side blows the solve up - a hanging node's near-massless parent takes 15 - 40 m/s from it and hands that to the jet's fresh
/// particles beside (ampm_ledge LIQUID_LEDGE_FINISH=1 paced by the wall clock, 12 at a time: 5 of 8 blown up with the
/// slaves, 6 of 10 without; whenever the first relayout lands at the second chunk; more solver iterations do not help).
/// One level, any of the three, the same runs: 0 of 24, no particle over 3 m/s. Which step at the seams is wrong is not
/// found yet (the hand-over, 2026-11-18): until then no seams. `ntile`: the tiles' particle counts (none known: all tiles)
fn one_level(lev: &mut [i32], ntile: &[f32]) {
    if std::env::var("LIQUID_AMPM_UNIFORM").is_ok_and(|v| v.trim() == "0") {
        return;
    }
    // the level most of the liquid's particles are given (the finer of two as heavy): a few splashed particles in coarse
    // tiles do not take the whole liquid to 16 mm (the first rule, the coarsest of any tile with liquid: ampm_body's 2 mL
    // ran over the box's edge 2 times in 6), a pinned nozzle tile does not take the bulk to its level
    let mut weight = [0.0f64; 8];
    for (l, n) in lev.iter().zip(ntile) {
        if *n > 0.0 {
            weight[(*l).clamp(0, 7) as usize] += f64::from(*n);
        }
    }
    let mut top = None;
    for (l, w) in weight.iter().enumerate() {
        if *w > 0.0 && top.is_none_or(|t: usize| *w > weight[t]) {
            top = Some(l);
        }
    }
    if let Some(top) = top.map(|t| t as i32).or_else(|| lev.iter().copied().max()) {
        lev.fill(top);
    }
}

fn controller_thread(mut ctrl: Controller, nt: [usize; 3]) -> Option<(std::sync::mpsc::Sender<CtlJob>, std::sync::mpsc::Receiver<CtlResult>)> {
    let (jobs, inbox) = std::sync::mpsc::channel::<CtlJob>();
    let (outbox, results) = std::sync::mpsc::channel::<CtlResult>();
    std::thread::Builder::new()
        .name("liquid AMPM controller".into())
        .spawn(move || {
            while let Ok(j) = inbox.recv() {
                let t0 = std::time::Instant::now();
                if let Some(p) = j.pins {
                    ctrl.set_pins(p.as_deref());
                }
                ctrl.set_walls(Some(&j.walls));
                ctrl.set_reach(if refine_on() { Some(&j.reach) } else { None });
                if let Some(wm) = ctrl.work.as_mut() {
                    wm.budget = j.budget;
                    wm.w_sub = j.w_sub;
                }
                ctrl.opts.keep_fine = !j.crowded;
                let (mut lev, info) = ctrl.update_stats(&j.v, &j.vm, j.n_particles, Some(&j.prev), Some(&j.ntile));
                one_level(&mut lev, &j.ntile);
                let flat = flat_tiles(&lev, nt, LEVELS);
                let r = CtlResult { lev, keep: info.keep_fine, flat, misplaced: j.misplaced, ms: t0.elapsed().as_secs_f64() * 1000.0 };
                if outbox.send(r).is_err() {
                    break;
                }
            }
        })
        .ok()?;
    Some((jobs, results))
}

/// The dynamic grid (05, the pour script's frame loop): the controller's thread and the clock, the layout, keep_fine
struct Layouts {
    jobs: std::sync::mpsc::Sender<CtlJob>,
    results: std::sync::mpsc::Receiver<CtlResult>,
    /// a plan is out (its result lands at a later chunk's start)
    pending: bool,
    /// (diagnostics, 2026-11-18) the chunks since the plan went out (LIQUID_AMPM_RELAYOUT_LAND)
    pending_chunks: u32,
    /// (2026-11-18) the last plan asked for room in the store (CtlJob::crowded)
    crowded: bool,
    started: Option<std::time::Instant>,
    /// how long this relayout held the worker so far (s): the statistics' read, then the resample
    blocked: f64,
    budget: f64,
    w_sub: f64,
    clock: RelayoutClock,
    lev: Vec<i32>,
    keep: Option<Vec<bool>>,
    n_rel: u32,
    pinned: bool,
    /// (diagnostics) at the last plan's statistics: particles alone in their finest tile with none in the 26 round it, and all
    /// (the splatter that lands as separate particles: the floor's "snow", 2026-11-14)
    isolated: (usize, usize),
    /// (2026-11-17) at the last plan's statistics: the tiles holding liquid and the nozzles, lowest and highest (recenter)
    occ: Option<([i32; 3], [i32; 3])>,
    /// the box's limit said (once a box)
    tight_said: bool,
}

/// (diagnostics) the particles alone in their finest tile with none in the 26 tiles round it, and all particles
fn isolated_particles(ntile: &[f32], nt: [usize; 3]) -> (usize, usize) {
    let at = |x: usize, y: usize, z: usize| (x * nt[1] + y) * nt[2] + z;
    let mut alone = 0usize;
    let mut all = 0usize;
    for x in 0..nt[0] {
        for y in 0..nt[1] {
            for z in 0..nt[2] {
                let n = ntile[at(x, y, z)];
                all += n as usize;
                if n != 1.0 {
                    continue;
                }
                let mut others = 0.0f32;
                for dx in -1i64..=1 {
                    for dy in -1i64..=1 {
                        for dz in -1i64..=1 {
                            let (qx, qy, qz) = (x as i64 + dx, y as i64 + dy, z as i64 + dz);
                            if (dx, dy, dz) != (0, 0, 0) && qx >= 0 && qy >= 0 && qz >= 0
                                && (qx as usize) < nt[0] && (qy as usize) < nt[1] && (qz as usize) < nt[2]
                            {
                                others += ntile[at(qx as usize, qy as usize, qz as usize)];
                            }
                        }
                    }
                }
                if others == 0.0 {
                    alone += 1;
                }
            }
        }
    }
    (alone, all)
}

fn ntiles_usize(e: &Ampm) -> [usize; 3] {
    [e.p.ntiles[0] as usize, e.p.ntiles[1] as usize, e.p.ntiles[2] as usize]
}

/// The nozzles' tiles held while they emit (the pour's hard pins round its nozzle column): the tile of each MPM emitter's
/// nozzle and of the jet a tile and two ahead, a tile round each. (2026-11-17, item a') At the level whose cells
/// are no coarser than the jet across, h0 2^L <= d, d = 2 sqrt(rate / (speed pi)) (`jet_d`, the emitter's last while it
/// flowed: kept through the pauses between spurts, so a spurt starts on cells that resolve it) - and held whatever the work
/// budget's floor. The game's finish blew up at a job's start when the budget had relaxed the pins to level 2: a 4.6 mm jet
/// on 8 mm cells fills them only in part, and the cell forces on corners of very unequal mass took a node of 3e-10 kg to
/// 47 m/s (2026-11-17, LIQUID_AMPM_TRACE). It did not hold (finish_move blew up in two games of three: sparse cells turn
/// up away from the nozzle too) and cost the feel (48 substeps a chunk, 85 - 90 ms behind), so it is a switch:
/// LIQUID_AMPM_PINS=jet; =0: level 0 held (a); the default: level 0 relaxed to the budget's floor, as before
fn pins(e: &Ampm, emitters: &[EmitterInput], types: &[LiquidType], jet_d: &HashMap<i32, f64>) -> Option<Vec<i32>> {
    let nt = e.p.ntiles;
    let tile = 4.0 * e.p.h0;
    let mut pin = vec![-1i32; (nt[0] * nt[1] * nt[2]) as usize];
    let mut any = false;
    let mode = pin_mode();
    for em in emitters.iter().filter(|em| types.get(em.kind.max(0) as usize).is_some_and(|t| t.mpm)) {
        let level = match (mode, jet_d.get(&em.id)) {
            (PinMode::Jet, Some(&d)) => ((d / e.p.h0).log2().floor() as i32).clamp(0, LEVELS),
            (PinMode::Jet, None) => continue,
            _ if em.rate > 0.0 => 0,
            _ => continue,
        };
        let len = (em.dir[0] * em.dir[0] + em.dir[1] * em.dir[1] + em.dir[2] * em.dir[2]).sqrt().max(1e-6);
        for ahead in [0.0, 1.0, 2.0] {
            let x: Vec<f64> = (0..3).map(|a| f64::from(em.pos[a]) - e.p.origin[a] + f64::from(em.dir[a] / len) * ahead * tile).collect();
            let t: Vec<i32> = (0..3).map(|a| ((x[a] / tile).floor() as i32).clamp(0, nt[a] - 1)).collect();
            for dx in -1..=1 {
                for dy in -1..=1 {
                    for dz in -1..=1 {
                        let q = [t[0] + dx, t[1] + dy, t[2] + dz];
                        if (0..3).all(|a| q[a] >= 0 && q[a] < nt[a]) {
                            let c = &mut pin[((q[0] * nt[1] + q[1]) * nt[2] + q[2]) as usize];
                            *c = if *c < 0 { level } else { (*c).min(level) };
                            any = true;
                        }
                    }
                }
            }
        }
    }
    any.then_some(pin)
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum PinMode {
    /// the jet's own level, held (a', LIQUID_AMPM_PINS=jet)
    Jet,
    /// level 0, held (a, LIQUID_AMPM_PINS=0)
    Zero,
    /// level 0, relaxed to the work budget's floor (the default, as before 2026-11-17)
    Relax,
}

fn pin_mode() -> PinMode {
    match std::env::var("LIQUID_AMPM_PINS").as_deref() {
        Ok("jet") => PinMode::Jet,
        Ok("0") => PinMode::Zero,
        _ => PinMode::Relax,
    }
}

/// the emitters' jet diameters while they flow, d = 2 sqrt(rate / (speed pi)) (m), kept by id through their pauses
fn note_jets(jet_d: &mut HashMap<i32, f64>, emitters: &[EmitterInput]) {
    for em in emitters.iter().filter(|em| em.rate > 0.0 && em.speed > 0.0) {
        jet_d.insert(em.id, 2.0 * (f64::from(em.rate) / (f64::from(em.speed) * std::f64::consts::PI)).sqrt());
    }
}

/// (2026-11-17) The controller as the engine's making sets it up (keep in step with it there): the pour's, the work budget
/// for the real-time target, the pins and their mode, the wall films' weight off unless LIQUID_AMPM_REFINE
fn new_controller(e: &Ampm, nt: [usize; 3], pin: Option<&[i32]>) -> Controller {
    let c = e.p.sound();
    let mut wm = WorkModel::pour(THROUGHPUT, REALTIME, c, 30.0, LEVELS);
    wm.budget = THROUGHPUT / REALTIME;
    wm.w_sub = 0.35e-3 * THROUGHPUT;
    let mut ctrl = Controller::pour(H0, LEVELS, nt, pin, wm);
    ctrl.spec.budget = BUDGET;
    ctrl.opts.relax_pins = pin_mode() == PinMode::Relax;
    if !refine_on() {
        ctrl.spec.wall_importance = 0.0;
    }
    ctrl
}

/// (2026-11-17: no liquid lost silently) Where the box goes to keep the liquid inside: the tiles holding
/// liquid (and the nozzles) from `lo` to `hi`; along an axis where they come within RECENTER_MARGIN tiles of a face and
/// fit with that margin on both sides, the shift (tiles, a multiple of 8: the coarsest level's octree stays aligned) that
/// centres them. The margin: what the liquid travels before the next relayout lands (some 0.4 m/s over 0.1 - 0.3 s).
/// The axes it cannot fit along come back in the second value (the liquid past those faces is lost, counted). A shift is
/// taken only when it leaves the liquid farther from the nearer face than it is now: where no multiple of 8 keeps the margin
/// on both sides, the nearest to centred only swapped which face was near, and the box went back and forth every chunk (the
/// game, 2026-11-17 flx2: 22 moves in 10 s, each dropping the bricks)
const RECENTER_MARGIN: i32 = 12;
fn recenter(lo: [i32; 3], hi: [i32; 3], nt: [usize; 3]) -> (Option<[i32; 3]>, [bool; 3]) {
    let mut d = [0i32; 3];
    let mut tight = [false; 3];
    for a in 0..3 {
        let n = nt[a] as i32;
        let ext = hi[a] - lo[a] + 1;
        if lo[a] >= RECENTER_MARGIN && hi[a] <= n - 1 - RECENTER_MARGIN {
            continue;
        }
        if ext + 2 * RECENTER_MARGIN > n {
            tight[a] = true;
            continue;
        }
        let s = ((f64::from(lo[a] - (n - ext) / 2) / 8.0).round() as i32) * 8;
        let before = lo[a].min(n - 1 - hi[a]);
        let after = (lo[a] - s).min(n - 1 - (hi[a] - s));
        if after > before {
            d[a] = s;
        }
    }
    (d.iter().any(|&x| x != 0).then_some(d), tight)
}

#[cfg(test)]
mod tests {
    use super::recenter;

    #[test]
    fn recenter_moves_only_when_it_helps() {
        let nt = [96, 96, 96];
        // inside the margins: stays
        assert_eq!(recenter([20, 20, 20], [70, 70, 70], nt), (None, [false; 3]));
        // near the low face along x, room to centre: by a multiple of 8 towards it
        let (d, tight) = recenter([3, 20, 20], [40, 70, 70], nt);
        assert_eq!(tight, [false; 3]);
        let d = d.expect("a shift");
        assert_eq!(d[0] % 8, 0);
        assert!(d[0] < 0 && 3 - d[0] >= 12 && 40 - d[0] <= 83, "{d:?}");
        // the game's flx2: 66 tiles wide, no multiple of 8 keeps 12 on both sides - no back and forth
        assert_eq!(recenter([11, 30, 30], [76, 60, 60], nt), (None, [false; 3]));
        assert_eq!(recenter([19, 30, 30], [84, 60, 60], nt), (None, [false; 3]));
        // wider than the box less its margins: tight, no shift
        assert_eq!(recenter([2, 30, 30], [90, 60, 60], nt), (None, [true, false, false]));
    }
}

/// LIQUID_AMPM_REFINE=1: the controller weighs the wall films and the tiles the liquid reaches (off by default, 2026-11-14)
fn refine_on() -> bool {
    std::env::var("LIQUID_AMPM_REFINE").is_ok_and(|v| v == "1")
}

/// How far ahead (s) the tile statistics follow the liquid (Ampm::record_tile_stats: the wall films, the tiles it reaches):
/// until the layout after the plan they feed can land - the chunk this plan lands in, the clock's fewest frames before the
/// next plan, and the chunk that one lands in, each at most MAX_LAG of the liquid's time (a chunk catches up no more)
fn wall_look(every_min: u32, frame_dt: f64) -> f32 {
    (f64::from(every_min + 2) * frame_dt.clamp(0.0, MAX_LAG)) as f32
}

/// the engine's records (the active ones) as the controller's particles (f64; the gel state in aux: csv, xi, Er, En, then the
/// polymer's conformation, 2026-11-17: copied to split children, mass-averaged on merges);
/// public for the offline checks that relayout as the game does (tests/gpu/ampm_hires.rs)
pub fn to_ctl(recs: &[[f32; RECORD_FLOATS]]) -> CtlParticles {
    let act: Vec<&[f32; RECORD_FLOATS]> = recs.iter().filter(|r| r[63].to_bits() == 1).collect();
    let n = act.len();
    let v3 = |r: &[f32; RECORD_FLOATS], i: usize| [f64::from(r[i]), f64::from(r[i + 1]), f64::from(r[i + 2])];
    let m3 = |r: &[f32; RECORD_FLOATS], i: usize| [v3(r, i), v3(r, i + 3), v3(r, i + 6)];
    let mut p = CtlParticles {
        x: Vec::with_capacity(n),
        v: Vec::with_capacity(n),
        c: Vec::with_capacity(n),
        j: Vec::with_capacity(n),
        m: Vec::with_capacity(n),
        v0: Vec::with_capacity(n),
        lam: Vec::with_capacity(n),
        m2: Vec::with_capacity(n),
        mat: Vec::with_capacity(n),
        d: Vec::with_capacity(n),
        w: Vec::with_capacity(n),
        naux: 26,
        aux: Vec::with_capacity(n * 26),
    };
    for r in act {
        p.x.push(v3(r, 0));
        p.v.push(v3(r, 3));
        p.c.push(m3(r, 6));
        p.j.push(1.0 + f64::from(r[15]));
        p.v0.push(f64::from(r[16]));
        p.m.push(f64::from(r[17]));
        p.d.push(m3(r, 18));
        p.w.push(v3(r, 27));
        p.lam.push(r[30].to_bits() as i32);
        p.mat.push(r[31].to_bits() as i32);
        p.m2.push(m3(r, 32));
        for k in 0..20 {
            p.aux.push(f64::from(r[41 + k]));
        }
        for k in 0..6 {
            p.aux.push(f64::from(r[64 + k]));
        }
    }
    p
}

pub fn from_ctl(p: &CtlParticles) -> Vec<[f32; RECORD_FLOATS]> {
    let n = p.x.len();
    let mut out = vec![[0f32; RECORD_FLOATS]; n];
    for (i, r) in out.iter_mut().enumerate() {
        for a in 0..3 {
            r[a] = p.x[i][a] as f32;
            r[3 + a] = p.v[i][a] as f32;
            r[27 + a] = p.w[i][a] as f32;
            for b in 0..3 {
                r[6 + 3 * a + b] = p.c[i][a][b] as f32;
                r[18 + 3 * a + b] = p.d[i][a][b] as f32;
                r[32 + 3 * a + b] = p.m2[i][a][b] as f32;
            }
        }
        r[15] = (p.j[i] - 1.0) as f32;
        r[16] = p.v0[i] as f32;
        r[17] = p.m[i] as f32;
        r[30] = f32::from_bits(p.lam[i] as u32);
        r[31] = f32::from_bits(p.mat[i] as u32);
        for k in 0..20.min(p.naux) {
            r[41 + k] = p.aux[i * p.naux + k] as f32;
        }
        for k in 20..26.min(p.naux) {
            r[64 + k - 20] = p.aux[i * p.naux + k] as f32;
        }
    }
    out
}

/// The bricks a list binds (every AMPM list binds the solid in use) marked busy until that list's value, before it is
/// submitted: the bridge builds only into bricks no AMPM work in flight binds
fn hold_bricks(shared: &Arc<(Mutex<Shared>, Condvar)>, adopted: Option<usize>, until: u64) {
    if let (Some(b), Ok(mut s)) = (adopted, shared.0.lock()) {
        s.bricks_busy[b] = s.bricks_busy[b].max(until);
    }
}

fn run_now(queue: &ID3D12CommandQueue, list: &ID3D12GraphicsCommandList4, fence: &ID3D12Fence, value: &mut u64) {
    let _ = unsafe { list.Close() };
    unsafe { queue.ExecuteCommandLists(&[Some(windows::core::Interface::cast(list).unwrap())]) };
    *value += 1;
    let _ = unsafe { queue.Signal(fence, *value) };
    wait_fence(fence, *value);
}

fn make_exchange(dev: &ID3D12Device5, e: &Ampm) -> Option<Exchange> {
    let make = |bytes: u64| -> Option<ID3D12Resource> {
        let heap = D3D12_HEAP_PROPERTIES { Type: D3D12_HEAP_TYPE_DEFAULT, ..Default::default() };
        let desc = crate::system::buffer_desc(bytes, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
        let mut out: Option<ID3D12Resource> = None;
        unsafe { dev.CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_COMMON, None, &mut out) }.ok()?;
        out
    };
    let snaps: Vec<ID3D12Resource> = (0..SNAPS).map(|_| make(e.snapshot_bytes())).collect::<Option<_>>()?;
    let snaps: [ID3D12Resource; SNAPS] = snaps.try_into().ok()?;
    let bricks: Vec<ID3D12Resource> = (0..BRICKS).map(|_| make(e.brick_bytes())).collect::<Option<_>>()?;
    let bricks: [ID3D12Resource; BRICKS] = bricks.try_into().ok()?;
    let tiles = e.p.ntiles.iter().map(|&n| n as u64).product::<u64>();
    let left_mark = make(LEFT_MARK_BYTES)?;
    Some(Exchange { snaps, bricks, left_mark, map_quads: (tiles * 4).div_ceil(16) as u32, max_requests: e.p.max_requests, capacity: e.n_cap })
}

/// The engine's parameters for the game: the reference's production configuration (semi-implicit, CG 16, Q1, J-bar
/// every substep with the density correction, the semen model, surface tension, no slip; 06 / 08) with the liquid
/// type's density and surface tension, our solids, gravity down -y, the box round the first emission
fn game_params(origin: [f64; 3], types: &[LiquidType], kind: usize, kill_height: f32, gravity: f32, v_ref: f64) -> Params {
    let t = types.get(kind).copied();
    let mut p = Params::default();
    p.h0 = H0;
    p.k = LEVELS;
    p.ntiles = [TILES, TILES, TILES];
    p.max_particles = CAPACITY;
    p.rho = t.map_or(1020.0, |t| f64::from(t.density.max(500.0)));
    p.semi = true;
    p.cg_iters = 16;
    // (2026-11-17) LIQUID_AMPM_SLAVE_FLOOR=f: the sparse nodes' slave floor (Params::slave_floor; 0: off)
    if let Some(f) = std::env::var("LIQUID_AMPM_SLAVE_FLOOR").ok().and_then(|v| v.trim().parse::<f64>().ok()).filter(|f| (0.0..1.0).contains(f)) {
        p.slave_floor = f;
    }
    // (2026-11-17) LIQUID_AMPM_MOMSHARE=0: the finish node by node as before D (Params::mom_share); LIQUID_AMPM_MOMSHARE_LIGHT=f:
    // the nodes under f of a full one share the missing momentum (0: all; Params::mom_share_light)
    if std::env::var("LIQUID_AMPM_MOMSHARE").is_ok_and(|v| v == "0") {
        p.mom_share = false;
    }
    // (diagnostics, 2026-11-17) LIQUID_AMPM_FAST_SPEED=v: the first-fast particle / node records from v m/s (15 by default)
    if let Some(v) = std::env::var("LIQUID_AMPM_FAST_SPEED").ok().and_then(|v| v.trim().parse::<f64>().ok()).filter(|v| *v > 0.0) {
        p.fast_speed = v;
    }
    // (2026-11-17) LIQUID_AMPM_SLAVE_GRAD=0: a slave's velocity its master's alone (Params::slave_grad)
    if std::env::var("LIQUID_AMPM_SLAVE_GRAD").is_ok_and(|v| v == "0") {
        p.slave_grad = false;
    }
    // (diagnostics, 2026-11-17, the start-of-job blow-up's bisection) LIQUID_AMPM_RESPIN=0: no spin conversion (Params::respin)
    if std::env::var("LIQUID_AMPM_RESPIN").is_ok_and(|v| v == "0") {
        p.respin = false;
    }
    // (2026-11-18, diagnostics: the splash's "flour") LIQUID_AMPM_CSS_GATE=lo,hi: the surface tension's gate on the local fill
    if let Some((lo, hi)) = std::env::var("LIQUID_AMPM_CSS_GATE").ok().and_then(|v| {
        let mut it = v.split(',').map(|x| x.trim().parse::<f64>());
        Some((it.next()?.ok()?, it.next()?.ok()?))
    }) {
        p.css_gate = (lo, hi);
    }
    // (2026-11-18, A, item (i)) LIQUID_AMPM_PRESSURE=1: the pressure as a projection apart from the viscous solve
    // (Params::pressure; LIQUID_AMPM_PITERS its CG iterations, 30)
    if std::env::var("LIQUID_AMPM_PRESSURE").is_ok_and(|v| v == "1") {
        p.pressure = true;
        // what the two solves need (hires, the game's layout: the viscous one 4e-6 after 8, the pressure 2e-6 after 12)
        p.cg_iters = 8;
        p.p_iters = 12;
        if let Some(n) = std::env::var("LIQUID_AMPM_CG").ok().and_then(|v| v.parse::<u32>().ok()) {
            p.cg_iters = n.clamp(1, 62);
        }
        if let Some(n) = std::env::var("LIQUID_AMPM_PITERS").ok().and_then(|v| v.parse::<u32>().ok()) {
            p.p_iters = n.clamp(1, 62);
        }
        p.p_keep_sound = !std::env::var("LIQUID_AMPM_PSOUND").is_ok_and(|v| v == "0");
        p.p_guards = std::env::var("LIQUID_AMPM_PGUARDS").is_ok_and(|v| v == "1");
        // (diagnostics, 2026-11-18: which explicit term runs away at the projection's long steps) no material (Newtonian, no gel)
        if std::env::var("LIQUID_AMPM_NOMAT").is_ok_and(|v| v == "1") {
            p.material = None;
        }
        // (diagnostics) LIQUID_AMPM_MATX=noyield (the viscosity's yield 0) / nogel (the gel network's moduli 0)
        if let (Ok(x), Some(m)) = (std::env::var("LIQUID_AMPM_MATX"), p.material.as_mut()) {
            if x == "noyield" {
                m.tau_y_dyn = 0.0;
            } else if x == "nogel" {
                m.g_r = 0.0;
                m.g_gel = 0.0;
            }
        }
        if let Some(d) = std::env::var("LIQUID_AMPM_PSTAB").ok().and_then(|v| v.parse::<f64>().ok()) {
            p.p_stab = d.max(0.0);
        }
        if let Some(f) = std::env::var("LIQUID_AMPM_PFILL").ok().and_then(|v| v.parse::<f64>().ok()) {
            p.p_fill = f.max(0.0);
        }
        if let Some(b) = std::env::var("LIQUID_AMPM_PDRIFT").ok().and_then(|v| v.parse::<f64>().ok()) {
            p.p_drift = b.clamp(0.0, 1.0);
        }
    }
    // (2026-11-18, strings and hanging drops) LIQUID_AMPM_ADHESION=1: the wetted solids hold their liquid (Params::adhesion)
    if std::env::var("LIQUID_AMPM_ADHESION").is_ok_and(|v| v == "1") {
        p.adhesion = true;
    }
    // (diagnostics, 2026-11-17, B's halves) LIQUID_AMPM_SLAVE_TREE=0: no isolated node hung on its local maximum
    // (Params::slave_tree); LIQUID_AMPM_SLAVE_NOPARENT=0: a hanging node's parent may be a slave as before (Params::slave_no_parent,
    // on by default)
    if std::env::var("LIQUID_AMPM_SLAVE_TREE").is_ok_and(|v| v == "0") {
        p.slave_tree = false;
    }
    if let Ok(v) = std::env::var("LIQUID_AMPM_SLAVE_NOPARENT") {
        p.slave_no_parent = v != "0";
    }
    // (diagnostics, 2026-11-17, the blow-up's bisection: B involved) LIQUID_AMPM_SLAVE_MODE=m: the slaves' velocity for the
    // particles (Params::slave_mode; 1: the master's alone, no gradient term)
    if let Some(m) = std::env::var("LIQUID_AMPM_SLAVE_MODE").ok().and_then(|v| v.trim().parse::<u32>().ok()).filter(|m| *m <= 2) {
        p.slave_mode = m;
    }
    // (2026-11-18, the flattening) LIQUID_AMPM_CSSG=1: the surface tension and the Young layer on the grid (Params::css_grid)
    p.css_grid = css_grid();

    if let Some(f) = std::env::var("LIQUID_AMPM_MOMSHARE_LIGHT").ok().and_then(|v| v.trim().parse::<f64>().ok()).filter(|f| (0.0..=1.0).contains(f)) {
        p.mom_share_light = f;
    }
    // (diagnostics, 2026-11-17) LIQUID_AMPM_CG=n: the game's PCG iterations (the build before 24f9517 ran 8)
    if let Some(n) = std::env::var("LIQUID_AMPM_CG").ok().and_then(|v| v.trim().parse::<u32>().ok()).filter(|&n| n <= 62) {
        p.cg_iters = n;
    }
    // (2026-11-14) always the 16 iterations: a stop at convergence was tried and dropped (design section 85)
    p.material = Some(Material::default());
    // (2026-11-18: it looked like something thinner than semen) LIQUID_AMPM_MAT="tau_y_dyn=3.9,t_coag=10,xi0=0":
    // the material's values by name (Params::apply_material_text)
    // LIQUID_AMPM_FENE=lambda,eta_p,L2 (2026-11-18, the same: the game's semen has no polymer - no strings, no recoil, a
    // landing glob smears into a trail): the FENE-P polymer beside the solvent and the gel (s, Pa s, -)
    if let Ok(v) = std::env::var("LIQUID_AMPM_FENE") {
        let f: Vec<f64> = v.split(',').filter_map(|x| x.trim().parse::<f64>().ok()).collect();
        if f.len() == 3 && f[0] > 0.0 && f[1] > 0.0 && f[2] > 3.0 {
            p.fene = Some(crate::ampm::Fene { lambda: f[0], eta_p: f[1], l2: f[2] });
            crate::state::log(&format!("liquid: AMPM polymer from LIQUID_AMPM_FENE: lambda {} s, eta_p {} Pa s, L2 {}", f[0], f[1], f[2]));
        }
    }
    // LIQUID_AMPM_POLY_DOF=0 (2026-11-19, diagnostics: what stretches the polymer to its limit in a jet - its own
    // extension, or the velocity gradients of nodes with next to no mass): the polymer's light nodes under B and D as any
    if std::env::var("LIQUID_AMPM_POLY_DOF").is_ok_and(|v| v.trim() == "0") {
        p.poly_dof = false;
        crate::state::log("liquid: AMPM polymer nodes under the guards B and D (LIQUID_AMPM_POLY_DOF=0)");
    }
    if let Ok(t) = std::env::var("LIQUID_AMPM_MAT") {
        let took = p.apply_material_text(&t);
        crate::state::log(&format!("liquid: AMPM material from LIQUID_AMPM_MAT: {took}"));
    }
    p.gamma = t.map_or(0.05, |t| f64::from(t.surface_tension).max(0.0));
    p.contact_angle = Some(60.0);
    p.wall_slip = Some(0.0);
    p.gravity = [0.0, -f64::from(gravity), 0.0];
    // the speed of sound: c = max(10, v_ref / 0.1), v_ref the impact speed (the pour script's), K = rho c^2 (08 1)
    let c = (v_ref / 0.1).max(10.0);
    p.k_bulk = p.rho * c * c;
    p.solids = true;
    p.origin = origin;
    p.kill_height = Some(f64::from(kill_height));
    p.box_margin = 2.0 * H0;
    // LIQUID_AMPM_MAX_REQUESTS=<n> (diagnostics): a smaller room, to see the fail-safe hold what is left out
    p.max_requests = std::env::var("LIQUID_AMPM_MAX_REQUESTS").ok().and_then(|v| v.parse().ok()).filter(|&n: &u32| n >= 64).map(|n: u32| n.min(MAX_REQUESTS)).unwrap_or(MAX_REQUESTS);
    p.pool_blocks = POOL_BLOCKS;
    p
}

fn worker(dev: ID3D12Device5, fence: ID3D12Fence, bridge: ID3D12Fence, shared: Arc<(Mutex<Shared>, Condvar)>) {
    let fail = |why: &str| {
        log(&format!("liquid: AMPM stopped: {why}"));
        if let Ok(mut s) = shared.0.lock() {
            s.failed = true;
        }
    };
    // (2026-11-14) normal priority: high against the game's frame was measured no better (60 mL finish + finish_move, the
    // substep's GPU time median 1.63 ms high, 1.16 normal; real time median 1.9x high, 3.4x normal)
    let desc = D3D12_COMMAND_QUEUE_DESC { Type: D3D12_COMMAND_LIST_TYPE_COMPUTE, ..Default::default() };
    let Ok(queue) = (unsafe { dev.CreateCommandQueue::<ID3D12CommandQueue>(&desc) }) else {
        return fail("no compute queue");
    };
    let Ok(alloc) = (unsafe { dev.CreateCommandAllocator::<ID3D12CommandAllocator>(D3D12_COMMAND_LIST_TYPE_COMPUTE) }) else {
        return fail("no command allocator");
    };
    let Ok(list) = (unsafe { dev.CreateCommandList::<_, _, ID3D12GraphicsCommandList4>(0, D3D12_COMMAND_LIST_TYPE_COMPUTE, &alloc, None) }) else {
        return fail("no command list");
    };
    let _ = unsafe { list.Close() };
    let started = std::time::Instant::now();
    let pipes: Pipelines = match make_pipelines(&dev) {
        Ok(p) => p,
        Err(e) => return fail(&e),
    };
    log(&format!("liquid: AMPM's pipelines made in {:.0} ms", started.elapsed().as_secs_f64() * 1000.0));
    // the chunks' GPU time (two timestamps a chunk): the relayout clock's measured cost
    let mut stamps: Option<ID3D12QueryHeap> = None;
    let _ = unsafe { dev.CreateQueryHeap(&D3D12_QUERY_HEAP_DESC { Type: D3D12_QUERY_HEAP_TYPE_TIMESTAMP, Count: 2, NodeMask: 0 }, &mut stamps) };
    let stamp_rb = {
        let heap = D3D12_HEAP_PROPERTIES { Type: D3D12_HEAP_TYPE_READBACK, ..Default::default() };
        let desc = crate::system::buffer_desc(256, D3D12_RESOURCE_FLAG_NONE);
        let mut out: Option<ID3D12Resource> = None;
        let _ = unsafe { dev.CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_COPY_DEST, None, &mut out) };
        out
    };
    let frequency = unsafe { queue.GetTimestampFrequency() }.unwrap_or(0);
    let mut last_sub = 0u32;
    let mut lay: Option<Layouts> = None;
    let mut engine: Option<Ampm> = None;
    let mut exchange: Option<Arc<Exchange>> = None;
    let mut value = 0u64;
    let mut last_tick = 0u64;
    let mut sim_time: Option<f64> = None;
    let mut leak_logged = false; // (LIQUID_AMPM_LEAK_Y: logged once)
    let mut fast_logged = false; // (the first fast particle: logged once)
    let mut node_logged = false; // (the first fast grid node: logged once)
    let mut gone_logged = false; // (the first particle gone: logged once)
    // (2026-11-18, diagnostics: how the liquid breaks up in the air and on landing) LIQUID_AMPM_DUMP=<folder>: the particles
    // 30 times a simulated second, each a file p_<ms>.bin - the time (f64, s), the count (u32), then per particle its place
    // (world, m), velocity (m/s), volume (m3) and mass (kg) as 8 f32
    let dump_dir = std::env::var("LIQUID_AMPM_DUMP").ok().filter(|d| !d.is_empty());
    let mut dump_next = 0.0f64;
    let mut dumped: Option<f64> = None;
    let mut left_logged = false; // (the first liquid past a face handed on as film: logged once)
    let mut streams: HashMap<i32, Stream> = HashMap::new();
    // (2026-11-18, the ledger) the jets' poured game time (AmpmRuntime::submit), held until a chunk lets it out: an engine
    // still being made, or none yet, keeps it
    let mut pending: HashMap<i32, (EmitterInput, f64)> = HashMap::new();
    // (2026-11-17) the emitters' jet diameters while they flowed (pins)
    let mut jet_d: HashMap<i32, f64> = HashMap::new();
    let mut seed = 1u32;
    let mut vmax = 0.0f32;
    let mut stats = Stats::default();
    let mut adopted: Option<usize> = None;
    // the snapshot the bricks in use were built from; the chunks recorded (the streams' gate)
    let mut adopted_from: u64 = 0;
    // (2026-11-17) the first snapshot of the box as it is (it moved: bricks from before are for the old one)
    let mut brick_floor: u64 = 0;
    // the game time of the frame that traced the adopted bricks (their solid's pose)
    let mut adopted_time: f64 = 0.0;
    let mut chunk_no: u64 = 0;
    let mut latest_snap: Option<usize> = None;
    let mut prev_snap: Option<usize> = None;
    let mut submitted_at = std::time::Instant::now();
    // the game time the emitters were last taken at: they emit by game time (all their volume, whatever the
    // liquid's own time drops)
    let mut emitted_to: Option<f64> = None;
    // what the last chunk carried for the relayout: the tile statistics, the particles exported
    let mut stats_carried = false;
    let mut exported = false;
    loop {
        let (time, frame_dt, emitters, types, kill_height, gravity, clear, reset, ready, snap_busy, poured) = {
            let (m, cv) = &*shared;
            let Ok(mut s) = m.lock() else { return };
            while s.tick == last_tick && !s.stop {
                s = match cv.wait(s) {
                    Ok(g) => g,
                    Err(_) => return,
                };
            }
            if s.stop {
                break;
            }
            last_tick = s.tick;
            let c = std::mem::take(&mut s.clear);
            let r = std::mem::take(&mut s.reset);
            (s.time, s.frame_dt, s.emitters.clone(), s.types.clone(), s.kill_height, s.gravity, c, r, s.bricks_ready, s.snap_busy, std::mem::take(&mut s.pour))
        };
        // the last chunk done (this thread waits, not the render thread); its counters
        wait_fence(&fence, value);
        if let Some(e) = engine.as_mut() {
            if value > 0 {
                let (c, _) = e.read_counters();
                if let (Some(dir), Some(at)) = (dump_dir.as_ref(), dumped.take()) {
                    let recs = e.read_export();
                    let o = e.p.origin;
                    let mut b: Vec<u8> = Vec::with_capacity(12 + recs.len() * 32);
                    b.extend_from_slice(&at.to_le_bytes());
                    let alive: Vec<&[f32; RECORD_FLOATS]> = recs.iter().filter(|r| r[63].to_bits() == 1).collect();
                    b.extend_from_slice(&(alive.len() as u32).to_le_bytes());
                    for r in alive {
                        let x = [(o[0] + f64::from(r[0])) as f32, (o[1] + f64::from(r[1])) as f32, (o[2] + f64::from(r[2])) as f32];
                        for v in [x[0], x[1], x[2], r[3], r[4], r[5], r[16] * (1.0 + r[15]), r[17]] {
                            b.extend_from_slice(&v.to_le_bytes());
                        }
                    }
                    let _ = std::fs::write(std::path::Path::new(dir).join(format!("p_{:07}.bin", (at * 1000.0).round() as i64)), b);
                }
                // (2026-11-17) the polymer's tangent wave with the particles' speed (none without it)
                vmax = Ampm::vmax_from(&c).max(Ampm::polymer_wave_from(&c));
                stats.particles = c[4].saturating_sub(c[27]).min(c[4]);
                stats.blocks = c[0];
                stats.pool_overflow = c[2];
                stats.killed = c[27];
                stats.requests = c[25];
                stats.held = c[57];
                stats.wall_speed = f32::from_bits(c[58]);
                stats.wall_fast_chunk = c[59];
                stats.sparse_nodes = c[96];
                stats.slaves = c[100];
                stats.gone_ml = f64::from(c[103]) * 1e-6;
                stats.film_ml = f64::from(c[105]) * 1e-6;
                stats.light = [c[122] as f32, f32::from_bits(c[123]), f32::from_bits(c[124]), f32::from_bits(c[125])];
                stats.slave_grad = [c[126], c[127]];
                stats.gone_why_ml = [f64::from(c[109]) * 1e-6, f64::from(c[110]) * 1e-6];
                stats.slaves_left = c[102];
                stats.sparse_x = f32::from_bits(c[97]);
                stats.sparse_v = f32::from_bits(c[99]);
                stats.pushed = c[32];
                stats.squeezed = c[33];
                stats.push_run = c[34];
                stats.push_long = c[35];
                if c[40] != 0 && !gone_logged {
                    gone_logged = true;
                    let g = |i: usize| f32::from_bits(c[i]);
                    log(&format!("liquid: AMPM gone (diagnostics): the first particle gone at chunk {} ({} past the box's margin, {} under the kill height so far): at ({:.3}, {:.3}, {:.3}), its velocity ({:.3}, {:.3}, {:.3}) m/s; the solid's distance where it was {:.4} m; the box from ({:.3}, {:.3}, {:.3})", c[40], c[38], c[39], g(41), g(42), g(43), g(44), g(45), g(46), g(47), e.p.origin[0], e.p.origin[1], e.p.origin[2]));
                }
                if c[104] != 0 && !left_logged {
                    left_logged = true;
                    let g = |i: usize| f32::from_bits(c[i]);
                    log(&format!("liquid: AMPM's first liquid past a face on a surface, handed on as film: at ({:.3}, {:.3}, {:.3}); the box from ({:.3}, {:.3}, {:.3}), {:.3} m a side", g(106), g(107), g(108), e.p.origin[0], e.p.origin[1], e.p.origin[2], e.hi[0]));
                }
                if c[64] != 0 && !fast_logged {
                    fast_logged = true;
                    let g = |i: usize| f32::from_bits(c[i]);
                    log(&format!(
                        "liquid: AMPM fast (diagnostics): the first particle the grid gave over 15 m/s (or a non-finite speed) at chunk {}, substep {} of its list: at ({:.4}, {:.4}, {:.4}), the grid's velocity ({:.3e}, {:.3e}, {:.3e}) m/s, its own before ({:.3}, {:.3}, {:.3}); level {}, J - 1 {:.4}, |C| {:.3e} 1/s, the solid's distance {:.4} m, age {:.3} s, tr D / h^2 {:.4}, flat {}",
                        c[64], c[65], g(66), g(67), g(68), g(69), g(70), g(71), g(72), g(73), g(74), c[75] as i32, g(76), g(77), g(78), g(79), g(80), c[81]
                    ));
                }
                if c[82] != 0 && !node_logged {
                    node_logged = true;
                    let g = |i: usize| f32::from_bits(c[i]);
                    log(&format!(
                        "liquid: AMPM fast node (diagnostics): the first grid node the solve finished over the first-fast speed (15 m/s unless LIQUID_AMPM_FAST_SPEED) (or non-finite) at chunk {}, substep {} of its list: level {} at ({:.4}, {:.4}, {:.4}), after ({:.3e}, {:.3e}, {:.3e}) m/s, before the solve ({:.3e}, {:.3e}, {:.3e}) m/s, its mass {:.3e} kg; particle steps held so far {}; the solve's x ({:.3e}, {:.3e}, {:.3e}), A x / m ({:.3e}, {:.3e}, {:.3e}), dt F / m ({:.3e}, {:.3e}, {:.3e}), its neighbours' |x| at most {:.3e} m/s",
                        c[82], c[83], c[84] as i32, g(85), g(86), g(87), g(88), g(89), g(90), g(91), g(92), g(93), g(94), c[95],
                        g(112), g(113), g(114), g(115), g(116), g(117), g(118), g(119), g(120), g(121)
                    ));
                }
                // (2026-11-17, LIQUID_AMPM_TRACE) the first 600 chunks one line each: what the blow-ups at a job's start
                // grew from
                if stats.chunks < 600 && std::env::var_os("LIQUID_AMPM_TRACE").is_some() {
                    log(&format!(
                        "liquid: AMPM chunk {}: {} particles, {} blocks, {} substeps of {:.0} us, fastest {:.3} m/s (particles {:.3}, the polymer wave {:.3}), behind {:.3} s, held {}, pushed {}, gone {}, solid data {:.0} ms old, fastest solid surface {:.2} m/s, sparse nodes {} node-steps (|x| at most {:.3} m/s, |v*| {:.3}, |v| {:.3}), slaves {} node-steps (isolated hung on a local maximum {}, left their own {})",
                        c[7], stats.particles, c[0], stats.substeps, stats.dt * 1e6, vmax, Ampm::vmax_from(&c), Ampm::polymer_wave_from(&c), stats.behind, c[57], c[32], c[27], stats.solid_lag * 1000.0, f32::from_bits(c[58]), c[96], f32::from_bits(c[97]), f32::from_bits(c[98]), f32::from_bits(c[99]), c[100], c[101], c[102]
                    ));
                }
                if c[48] != 0 && !leak_logged {
                    leak_logged = true;
                    let g = |i: usize| f32::from_bits(c[i]);
                    log(&format!("liquid: AMPM leak (diagnostics): the first particle under LIQUID_AMPM_LEAK_Y at chunk {}: from y {:.4} to {:.4} m at x {:.3}, z {:.3}; its velocity y {:.3} m/s; the solid's distance there {:.4} m, where it was {:.4} m; its level {}", c[48], g(49), g(50), g(51), g(52), g(53), g(54), g(56), c[55]));
                }
                let low = f32::from_bits(c[28]);
                stats.lowest = if low < 1.0e29 { (e.p.origin[1] + f64::from(low)) as f32 } else { f32::NAN };
                let fixed = (u64::from(c[30]) | (u64::from(c[31]) << 32)) as i64;
                stats.volume = fixed as f64 / (9.2e12 / (64.0 * e.p.h0.powi(3)));
                stats.chunk_ms = submitted_at.elapsed().as_secs_f64() * 1000.0;
                // the chunk's GPU time from its timestamps
                if let (Some(rb), true) = (stamp_rb.as_ref(), frequency > 0) {
                    let mut ptr: *mut std::ffi::c_void = std::ptr::null_mut();
                    if unsafe { rb.Map(0, None, Some(&mut ptr)) }.is_ok() {
                        let t = unsafe { std::slice::from_raw_parts(ptr as *const u64, 2) };
                        let gpu = t[1].saturating_sub(t[0]) as f64 / frequency as f64;
                        unsafe { rb.Unmap(0, None) };
                        if gpu > 0.0 && gpu < 5.0 {
                            stats.chunk_ms = gpu * 1000.0;
                            if let Some(l) = lay.as_mut() {
                                if last_sub > 0 && stats.particles > 0 {
                                    l.clock.observe(gpu, last_sub, stats.particles as usize, THROUGHPUT);
                                }
                            }
                        }
                    }
                }
                stats.vmax = vmax;
                if let Ok(mut s) = shared.0.lock() {
                    s.stats = stats;
                }
                if c[2] > 0 && stats.chunks % 300 == 1 {
                    log(&format!("liquid: AMPM's block pool is full ({} blocks wanted of {}): liquid lost", c[2], e.cap));
                }
            }
            e.reset_uploads();
        }
        if clear {
            // a clear start: the engine goes (its box is placed anew at the next emission)
            engine = None;
            lay = None;
            streams.clear();
            pending.clear();
            sim_time = None;
            emitted_to = None;
            stats_carried = false;
            exported = false;
            latest_snap = None;
            prev_snap = None;
            // the next engine's bricks are new buffers: nothing taken, nothing waiting
            adopted = None;
            adopted_from = 0;
            brick_floor = 0;
            if let Ok(mut s) = shared.0.lock() {
                s.latest = None;
                s.prev = None;
                s.bricks_ready = None;
                s.bricks_adopted = None;
                s.stats = Stats::default();
            }
            stats = Stats::default();
        }
        if reset {
            // (2026-11-18, lq_reset) as a new worker's: the jitter's seed from its start, no jet widths, the once-only logs again
            seed = 1;
            jet_d.clear();
            vmax = 0.0;
            chunk_no = 0;
            last_sub = 0;
            adopted_time = 0.0;
            leak_logged = false;
            fast_logged = false;
            node_logged = false;
            gone_logged = false;
            left_logged = false;
        }
        for (id, (em, secs)) in poured {
            let p = pending.entry(id).or_insert((em, 0.0));
            p.0 = em;
            p.1 += secs;
        }
        if engine.is_none() {
            let Some(first) = emitters.iter().find(|e| e.rate > 0.0 && types.get(e.kind.max(0) as usize).is_some_and(|t| t.mpm)) else {
                continue;
            };
            // the emission counts from this frame on (the engine's making takes a few frames: their liquid is not lost)
            emitted_to = Some(time - frame_dt.clamp(0.0, 0.1));
            let half = TILES as f64 * 4.0 * H0 * 0.5;
            // its middle ahead of the jet: half a half-side along the jet's way across (none for a jet straight down). Centred
            // on the nozzle, the box ended 0.38 m ahead of a jet along her body; the liquid that ran on past its face was gone,
            // 1916 particles (3 mL) in the game's own finish with the thrusting loop, 2026-11-14
            let d = first.dir.map(f64::from);
            let dl = (d[0] * d[0] + d[1] * d[1] + d[2] * d[2]).sqrt().max(1e-9);
            let ahead = [0.5 * half * d[0] / dl, 0.5 * half * d[2] / dl];
            let origin = [first.pos[0] as f64 + ahead[0] - half, first.pos[1] as f64 - 0.65 * 2.0 * half, first.pos[2] as f64 + ahead[1] - half];
            // the impact speed: the fastest jet, a quarter more for the fall (the pour's sqrt(v^2 + 2 g z))
            let v_ref = emitters.iter().filter(|e| e.rate > 0.0).fold(0.0f64, |m, e| m.max(f64::from(e.speed))) * 1.25;
            let p = game_params(origin, &types, first.kind.max(0) as usize, kill_height, gravity, v_ref);
            let made = Ampm::with_pipelines(&dev, p, &pipes).and_then(|e| make_exchange(&dev, &e).map(|x| (e, x)).ok_or_else(|| "the exchange buffers".to_string()));
            match made {
                Ok((mut e, x)) => {
                    // the controller (the pour's: hard pins at the nozzles, the work budget for the real-time target)
                    // and its first plan, without liquid
                    let nt = ntiles_usize(&e);
                    let c = e.p.sound();
                    let mut wm = WorkModel::pour(THROUGHPUT, REALTIME, c, 30.0, LEVELS);
                    wm.budget = THROUGHPUT / REALTIME;
                    // the fixed cost of a substep in particle steps of this throughput (the pour's 24k + 9k were the CUDA
                    // engine's at 7e7; a substep here takes some 0.35 ms): the clock replaces it with what the chunks measure
                    wm.w_sub = 0.35e-3 * THROUGHPUT;
                    note_jets(&mut jet_d, &emitters);
                    let pin = pins(&e, &emitters, &types, &jet_d);
                    let mut ctrl = Controller::pour(H0, LEVELS, nt, pin.as_deref(), wm);
                    ctrl.spec.budget = BUDGET;
                    // (2026-11-17) the pins relaxed to the budget's floor unless LIQUID_AMPM_PINS holds them (pins)
                    ctrl.opts.relax_pins = pin_mode() == PinMode::Relax;
                    // (2026-11-14) the wall films and the tiles the liquid reaches (Controller::set_walls / set_reach) refine only
                    // with LIQUID_AMPM_REFINE=1 for now: their effect on where the liquid lies has no valid reference yet (the
                    // offline spurt slid to the box's wall at every resolution), and the finer levels cost substeps the frame
                    // cannot spare (no game run with them until then)
                    if !refine_on() {
                        ctrl.spec.wall_importance = 0.0;
                    }
                    // Its first plan with the liquid the jets will have put into their pinned tiles by the first relayout (their
                    // rate over the lag the requests reach, at their speed, as level-0 particles): with none, every level fit the
                    // work budget, the pins held the nozzles at the finest (2 mm) and the first chunk took 48 substeps of 0.64 ms -
                    // the 2 mm cells' sound-speed step - at 0.43x real time, a hitch at every jet's start, until the first relayout
                    // put the floor at level 2 (an FSR check, 2026-11-14). Now that floor from the start
                    let n_all = nt[0] * nt[1] * nt[2];
                    let (mut v0, mut vm0, mut nt0) = (vec![0f32; n_all], vec![0f32; n_all], vec![0f32; n_all]);
                    if let Some(p) = pin.as_deref() {
                        let horizon = (7.0 * frame_dt).clamp(0.06, 0.3);
                        let mut volume = 0.0f64;
                        let mut speed = 0.0f32;
                        for em in emitters.iter().filter(|em| em.rate > 0.0 && types.get(em.kind.max(0) as usize).is_some_and(|t| t.mpm)) {
                            volume += f64::from(em.rate) * horizon;
                            speed = speed.max(em.speed);
                        }
                        let pinned = p.iter().filter(|&&x| x >= 0).count().max(1);
                        let per = (volume / pinned as f64) as f32;
                        let particle = (H0 * H0 * H0 / 8.0) as f32; // a level-0 particle at full density (8 a cell)
                        for (i, &x) in p.iter().enumerate() {
                            if x >= 0 {
                                v0[i] = per;
                                vm0[i] = speed;
                                nt0[i] = (per / particle).ceil();
                            }
                        }
                    }
                    let (mut lev, info) = ctrl.update_from(&v0, &vm0, None, None, Some(&nt0));
                    one_level(&mut lev, &nt0);
                    let keep = info.keep_fine.clone();
                    // LIQUID_AMPM_LEVEL=k (diagnostics): one level everywhere, no controller
                    let fixed_level = std::env::var("LIQUID_AMPM_LEVEL").ok().and_then(|v| if v == "mix" { Some(2) } else { v.parse::<i32>().ok() }).map(|k| k.clamp(0, LEVELS));
                    if let Some(k) = fixed_level {
                        lev = vec![k; lev.len()];
                    }
                    // LIQUID_AMPM_LEVEL=mix (diagnostics): level 2 where x < the middle, 3 beyond (a seam through the middle)
                    if std::env::var("LIQUID_AMPM_LEVEL").is_ok_and(|v| v == "mix") {
                        for (i, l) in lev.iter_mut().enumerate() {
                            *l = if i / (nt[1] * nt[2]) < nt[0] / 2 { 2 } else { 3 };
                        }
                    }
                    let flat = flat_tiles(&lev, nt, LEVELS);
                    let r = unsafe { alloc.Reset().and_then(|_| list.Reset(&alloc, None)) };
                    if r.is_err() {
                        return fail("command list reset");
                    }
                    e.record_set_layout_keep(&list, &lev, Some(&flat), keep.as_deref());
                    lay = if fixed_level.is_some() {
                        None
                    } else {
                        let w_sub = ctrl.work.as_ref().map_or(0.35e-3 * THROUGHPUT, |w| w.w_sub);
                        let budget = ctrl.work.as_ref().map_or(THROUGHPUT / REALTIME, |w| w.budget);
                        match controller_thread(ctrl, nt) {
                            Some((jobs, results)) => Some(Layouts {
                                jobs,
                                results,
                                pending: false,
                                pending_chunks: 0,
                                crowded: false,
                                started: None,
                                blocked: 0.0,
                                budget,
                                w_sub,
                                clock: RelayoutClock::default(),
                                lev: lev.clone(),
                                keep: keep.clone(),
                                n_rel: 0,
                                pinned: pin.is_some(),
                                isolated: (0, 0),
                                occ: None,
                                tight_said: false,
                            }),
                            None => {
                                log("liquid: AMPM's controller thread did not start: the first layout stays");
                                None
                            }
                        }
                    };
                    e.min_level = fixed_level.unwrap_or(e.min_level);
                    let _ = unsafe { list.Close() };
                    unsafe { queue.ExecuteCommandLists(&[Some(windows::core::Interface::cast(&list).unwrap())]) };
                    value += 1;
                    let _ = unsafe { queue.Signal(&fence, value) };
                    wait_fence(&fence, value);
                    e.reset_uploads();
                    log(&format!(
                        "liquid: AMPM's box placed at ({:.3}, {:.3}, {:.3}), {:.3} m a side, {} mm cells, {:.0} MB",
                        origin[0],
                        origin[1],
                        origin[2],
                        e.hi[0],
                        H0 * 1000.0,
                        (e.bytes() + SNAPS as u64 * e.snapshot_bytes() + BRICKS as u64 * e.brick_bytes()) as f64 / 1048576.0
                    ));
                    let x = Arc::new(x);
                    exchange = Some(x.clone());
                    if let Ok(mut s) = shared.0.lock() {
                        s.exchange = Some(x);
                    }
                    engine = Some(e);
                    sim_time = Some(time);
                }
                Err(why) => return fail(&why),
            }
        }
        let (Some(e), Some(x)) = (engine.as_mut(), exchange.as_ref()) else { continue };
        // (diagnostics, 2026-11-18: the blow-up on a busy card) LIQUID_AMPM_STALL_MS=n: the worker waits n ms before each
        // chunk, as a card taken by other work makes it - the game's frames go on meanwhile
        if let Some(ms) = std::env::var("LIQUID_AMPM_STALL_MS").ok().and_then(|v| v.trim().parse::<u64>().ok()).filter(|&ms| ms > 0 && ms <= 2000) {
            std::thread::sleep(std::time::Duration::from_millis(ms));
        }
        // the time to catch up
        let st = sim_time.get_or_insert(time);
        let mut elapsed = time - *st;
        if elapsed < -1.0 {
            *st = time; // the clock went back (a new game)
            elapsed = 0.0;
        }
        if elapsed > MAX_LAG {
            *st = time - MAX_LAG;
            elapsed = MAX_LAG;
        }
        // a chunk moves the liquid at most two frames on (after a relayout's stall, a 0.1 s chunk took a jet past the
        // tiles its solid bricks were asked for); the rest waits for the next chunks, or is dropped past MAX_LAG
        elapsed = elapsed.min(2.0 * frame_dt.clamp(1.0 / 240.0, 1.0 / 20.0));
        if elapsed <= 1e-6 {
            continue;
        }
        let jet = emitters.iter().filter(|e| e.rate > 0.0).fold(0.0f32, |m, e| m.max(e.speed));
        let v = f64::from(vmax.max(jet));
        let c = e.p.sound();
        let fps_cap = 1.0 / 30.0;
        let h_min = H0 * f64::from(1u32 << e.min_level.clamp(0, 16));
        // (2026-11-18, A, F_PRESS) without the penalty's sound speed the explicit surface tension's own limit shows: the
        // capillary wave's, dt < sqrt(rho h^3 / (2 pi gamma)) (Brackbill, Kothe & Zemach 1992), gamma as the CSS has it
        // (st_calib); hidden under 4 h / c before (0.42 ms at 2 mm against 3.5), the hires jet blew up at 3.3 ms steps
        // (2026-11-19: steps past the rule's, for precision in real time, nothing of the physics left out)
        // LIQUID_AMPM_AC=k: k times the acoustic limit - the implicit bulk's, an accuracy limit of its solve (to be bought
        // with iterations, LIQUID_AMPM_CG); the capillary limit then shows as without a sound speed. ampm_hires, 0.49 mL at
        // 2 mm with all of it on: x4 .. x32 with 62 iterations keeps a resting drop within 8 % in a quarter of the
        // substeps, a landing within 10 % in under half (8bb3ecb)
        static AC: std::sync::OnceLock<f64> = std::sync::OnceLock::new();
        let ac = *AC.get_or_init(|| std::env::var("LIQUID_AMPM_AC").ok().and_then(|v| v.trim().parse::<f64>().ok()).filter(|k| *k >= 1.0).unwrap_or(1.0));
        let capillary = if (c > 0.0 && ac <= 1.0) || e.p.gamma <= 0.0 {
            f64::INFINITY
        } else {
            (e.p.rho * h_min.powi(3) / (2.0 * std::f64::consts::PI * e.p.gamma * e.p.st_calib)).sqrt()
        };
        let dt_max = (0.4 * h_min / (1.25 * v).max(0.3)).min(if c > 0.0 { ac * 4.0 * h_min / c } else { f64::INFINITY }).min(capillary).min(fps_cap);
        let mut n_sub = (elapsed / dt_max - 1e-9).ceil().max(1.0) as u32;
        let mut dt = elapsed / f64::from(n_sub);
        if n_sub > MAX_SUB {
            n_sub = MAX_SUB;
            dt = dt_max;
        }
        let emitting = emitters.iter().any(|em| em.rate > 0.0 && types.get(em.kind.max(0) as usize).is_some_and(|t| t.mpm));
        // (the emission below may still find nothing to step: then the liquid's clock follows the game, see there)
        let mut advance = dt * f64::from(n_sub);
        // ---- the relayout (the pour's frame loop): when the clock says (emitting forces it), the tile statistics, the
        // controller under the work budget, the particles resampled when the layout changed, at the consolidation
        // passes or when some are misplaced; this thread waits for its round trips (the frames do not)
        let mut new_layout: Option<(Vec<i32>, Vec<i32>, Option<Vec<bool>>)> = None;
        let mut reload: Option<Vec<[f32; RECORD_FLOATS]>> = None;
        let trace = std::env::var_os("LIQUID_AMPM_TRACE").is_some();
        let no_resample = std::env::var_os("LIQUID_AMPM_NORESAMPLE").is_some(); // diagnostics
        let mut lost_controller = false;
        if let Some(l) = lay.as_mut() {
            // the clock counts every chunk (its frames, the travel, the simulated time), a plan out or not
            let due = e.n_host > 0 && l.clock.due(f64::from(vmax), frame_dt.max(1e-3), 4.0 * h_min, emitting);
            if l.pending {
                // a plan back from the controller's thread: onto the particles as they are (every chunk while it was
                // out ended with them exported; no other work since)
                // (diagnostics, 2026-11-18, the start-of-job blow-up: where it lands decides it, and that followed the
                // machine's load - a plan landed a chunk sooner while the card was shared) LIQUID_AMPM_RELAYOUT_LAND=n: a
                // plan lands at the n-th chunk after it went out, held if back sooner, waited for if not
                l.pending_chunks += 1;
                let land = std::env::var("LIQUID_AMPM_RELAYOUT_LAND").ok().and_then(|v| v.trim().parse::<u32>().ok()).filter(|n| *n > 0);
                let got = match land {
                    Some(n) if l.pending_chunks < n => Err(std::sync::mpsc::TryRecvError::Empty),
                    Some(_) => l.results.recv().map_err(|_| std::sync::mpsc::TryRecvError::Disconnected),
                    None => l.results.try_recv(),
                };
                match got {
                    Ok(r) => {
                        l.pending = false;
                        let t0 = std::time::Instant::now();
                        let nt = ntiles_usize(e);
                        l.n_rel += 1;
                        let changed = r.lev != l.lev;
                        let full = l.n_rel % CONSOLIDATE_EVERY == 0;
                        if !no_resample && e.n_host > 0 && (changed || full || r.misplaced > 0) {
                            if !exported {
                                let rr = unsafe { alloc.Reset().and_then(|_| list.Reset(&alloc, None)) };
                                if rr.is_err() {
                                    return fail("command list reset");
                                }
                                e.record_export(&list);
                                hold_bricks(&shared, adopted, value + 1);
                    run_now(&queue, &list, &fence, &mut value);
                                e.reset_uploads();
                                stats.relayout_trips += 1;
                            }
                            let p = to_ctl(&e.read_export());
                            let n0 = p.x.len();
                            let tl = TileLayout::new(H0, LEVELS, nt, &r.lev, r.keep.as_deref());
                            let (p2, st) = if full { resample(p, &tl, ResampleParams::default()) } else { resample_local(p, &tl, 2, 0.5) };
                            let moved = st.n_split + st.n_merge + st.n_consolidate + st.n_tiny;
                            if moved > 0 || p2.x.len() != n0 || n0 != e.n_host as usize {
                                reload = Some(from_ctl(&p2));
                            }
                        }
                        let resample_ms = t0.elapsed().as_secs_f64() * 1000.0;
                        let since = l.started.map_or(0.0, |s| s.elapsed().as_secs_f64() * 1000.0);
                        if changed || r.keep != l.keep {
                            new_layout = Some((r.lev.clone(), r.flat, r.keep.clone()));
                            l.lev = r.lev;
                            l.keep = r.keep;
                        }
                        // (2026-11-17: no liquid lost silently) the box follows the liquid: when it comes within
                        // RECENTER_MARGIN tiles of a face, the box moves by whole octree groups to centre it - the origin,
                        // the particles (as they are, moved back by the same), the layout (moved, the new tiles the coarsest),
                        // the controller anew (its tiles moved), the bricks of the old box dropped (the particles wait for
                        // the new box's as without any; the bridge reads the origin from each snapshot's header). It cannot
                        // fit the liquid along an axis: said once, and what goes past those faces is counted (C_GONE_VOL)
                        if let Some((lo, hi)) = l.occ.take() {
                            let (shift, tight) = recenter(lo, hi, nt);
                            if tight.iter().any(|&b| b) && !l.tight_said {
                                l.tight_said = true;
                                log(&format!(
                                    "liquid: AMPM's box ({:.3} m a side) cannot hold the liquid along {}: it spans tiles {:?} - {:?}; what runs past those faces is lost (counted)",
                                    e.hi[0],
                                    ["x", "y", "z"].iter().zip(tight).filter(|(_, t)| *t).map(|(n, _)| *n).collect::<Vec<_>>().join(", "),
                                    lo,
                                    hi
                                ));
                            }
                            if let Some(d) = shift {
                                let mut recs = match reload.take() {
                                    Some(r) => r,
                                    None => {
                                        if !exported {
                                            let rr = unsafe { alloc.Reset().and_then(|_| list.Reset(&alloc, None)) };
                                            if rr.is_err() {
                                                return fail("command list reset");
                                            }
                                            e.record_export(&list);
                                            hold_bricks(&shared, adopted, value + 1);
                                            run_now(&queue, &list, &fence, &mut value);
                                            e.reset_uploads();
                                            stats.relayout_trips += 1;
                                        }
                                        e.read_export()
                                    }
                                };
                                let tile = 4.0 * e.p.h0;
                                let dx = [d[0] as f32 * tile as f32, d[1] as f32 * tile as f32, d[2] as f32 * tile as f32];
                                for r in recs.iter_mut() {
                                    r[0] -= dx[0];
                                    r[1] -= dx[1];
                                    r[2] -= dx[2];
                                }
                                reload = Some(recs);
                                let n_all = nt[0] * nt[1] * nt[2];
                                let (mut lev2, mut keep2) = (vec![LEVELS; n_all], l.keep.as_ref().map(|_| vec![false; n_all]));
                                for tx in 0..nt[0] as i32 {
                                    for ty in 0..nt[1] as i32 {
                                        for tz in 0..nt[2] as i32 {
                                            let s = [tx + d[0], ty + d[1], tz + d[2]];
                                            if (0..3).all(|a| s[a] >= 0 && s[a] < nt[a] as i32) {
                                                let from = ((s[0] as usize * nt[1]) + s[1] as usize) * nt[2] + s[2] as usize;
                                                let to = ((tx as usize * nt[1]) + ty as usize) * nt[2] + tz as usize;
                                                lev2[to] = l.lev[from];
                                                if let (Some(k2), Some(k1)) = (keep2.as_mut(), l.keep.as_ref()) {
                                                    k2[to] = k1[from];
                                                }
                                            }
                                        }
                                    }
                                }
                                let flat = flat_tiles(&lev2, nt, LEVELS);
                                new_layout = Some((lev2.clone(), flat, keep2.clone()));
                                l.lev = lev2;
                                l.keep = keep2;
                                let o = e.p.origin;
                                e.set_origin([o[0] + f64::from(d[0]) * tile, o[1] + f64::from(d[1]) * tile, o[2] + f64::from(d[2]) * tile]);
                                note_jets(&mut jet_d, &emitters);
                                let pin = pins(e, &emitters, &types, &jet_d);
                                match controller_thread(new_controller(e, nt, pin.as_deref()), nt) {
                                    Some((jobs, results)) => {
                                        l.jobs = jobs;
                                        l.results = results;
                                        l.pinned = pin.is_some();
                                    }
                                    None => lost_controller = true,
                                }
                                adopted = None;
                                brick_floor = value + 1;
                                stats.box_moves += 1;
                                log(&format!(
                                    "liquid: AMPM's box moved by ({}, {}, {}) tiles to keep the liquid inside (it spanned tiles {:?} - {:?}); its origin now ({:.3}, {:.3}, {:.3})",
                                    d[0], d[1], d[2], lo, hi, e.p.origin[0], e.p.origin[1], e.p.origin[2]
                                ));
                            }
                        }
                        // the clock's share: only what held this thread (the statistics' read, the resample)
                        let held = l.blocked + t0.elapsed().as_secs_f64();
                        l.clock.done(held);
                        if trace {
                            log(&format!(
                                "liquid: AMPM relayout {}: held the worker {:.1} ms (statistics {:.1}, resample {:.1}); controller {:.1} ms on its thread, \
                                 landed {:.0} ms after it started; levels {} - {}, budget {:.3e}, w_sub {:.0}, misplaced {}",
                                l.n_rel,
                                held * 1000.0,
                                l.blocked * 1000.0,
                                resample_ms,
                                r.ms,
                                since,
                                l.lev.iter().copied().min().unwrap_or(0),
                                l.lev.iter().copied().max().unwrap_or(0),
                                l.budget,
                                l.w_sub,
                                r.misplaced
                            ));
                        }
                        if l.n_rel % 30 == 1 {
                            log(&format!(
                                "liquid: AMPM relayout {}: levels from {} (h_min {:.0} mm), {} particles, {} misplaced, held the worker {:.1} ms, \
                                 controller {:.1} ms on its own thread{}; {} of {} particles alone (none in their tile's 27)",
                                l.n_rel,
                                l.lev.iter().copied().min().unwrap_or(0),
                                H0 * 1000.0 * f64::from(1u32 << l.lev.iter().copied().min().unwrap_or(0).clamp(0, 16)),
                                e.n_host,
                                r.misplaced,
                                held * 1000.0,
                                r.ms,
                                if reload.is_some() { ", resampled" } else { "" },
                                l.isolated.0,
                                l.isolated.1
                            ));
                        }
                    }
                    Err(std::sync::mpsc::TryRecvError::Empty) => {}
                    Err(std::sync::mpsc::TryRecvError::Disconnected) => lost_controller = true,
                }
            } else if due {
                // a plan starts: the tile statistics (the last chunk's end carried them when the clock foresaw this; nothing
                // ran since: they are the liquid as it is; else one round trip) to the controller's thread. The chunks go on
                // with the layout they have until the plan lands
                let t0 = std::time::Instant::now();
                if !stats_carried {
                    let rr = unsafe { alloc.Reset().and_then(|_| list.Reset(&alloc, None)) };
                    if rr.is_err() {
                        return fail("command list reset");
                    }
                    e.record_tile_stats(&list, wall_look(l.clock.every_min, frame_dt));
                    hold_bricks(&shared, adopted, value + 1);
                    run_now(&queue, &list, &fence, &mut value);
                    e.reset_uploads();
                    stats.relayout_trips += 1;
                }
                let (v, vm, ntile, misplaced) = e.read_tile_stats();
                l.isolated = isolated_particles(&ntile, ntiles_usize(e));
                let n_particles = ntile.iter().map(|&k| k as usize).sum::<usize>();
                note_jets(&mut jet_d, &emitters);
                let pin = pins(e, &emitters, &types, &jet_d);
                let set_pins = if pin.is_some() || l.pinned {
                    l.pinned = pin.is_some();
                    Some(pin)
                } else {
                    None
                };
                l.budget = l.clock.physics_budget(THROUGHPUT, REALTIME);
                l.w_sub = l.clock.w_sub(l.w_sub);
                let walls = e.read_tile_walls();
                let reach = e.read_tile_reach();
                // (2026-11-17) the tiles holding liquid and the nozzles: where the box must keep them (recenter)
                {
                    let ntu = ntiles_usize(e);
                    let (mut lo, mut hi) = ([i32::MAX; 3], [i32::MIN; 3]);
                    let mut take = |t: [i32; 3]| {
                        for a in 0..3 {
                            lo[a] = lo[a].min(t[a]);
                            hi[a] = hi[a].max(t[a]);
                        }
                    };
                    for (i, &c) in ntile.iter().enumerate() {
                        if c > 0.0 {
                            take([(i / (ntu[1] * ntu[2])) as i32, ((i / ntu[2]) % ntu[1]) as i32, (i % ntu[2]) as i32]);
                        }
                    }
                    let tile = 4.0 * e.p.h0;
                    for em in emitters.iter().filter(|em| types.get(em.kind.max(0) as usize).is_some_and(|t| t.mpm)) {
                        take([0, 1, 2].map(|a| ((f64::from(em.pos[a]) - e.p.origin[a]) / tile).floor() as i32));
                    }
                    l.occ = (lo[0] <= hi[0]).then_some((lo, hi));
                }
                // (2026-11-18, the store full: the finish repro's 113 mL into 69632 particles of ~1 uL, 30 mL never laid; the user
                // sets the volume, two finishes add up) past ROOM of the store the fine particles kept in coarser tiles (an
                // under-resolved film's, a jet's) are merged into their tiles' level: the liquid is never turned away for want of
                // particles, it is held in fewer, larger ones where the grid is coarse anyway
                let crowded = n_particles as f64 > ROOM * f64::from(e.n_cap);
                if crowded != l.crowded {
                    l.crowded = crowded;
                    log(&format!(
                        "liquid: AMPM's particles {} of the store's {}: {}",
                        n_particles,
                        e.n_cap,
                        if crowded { "the fine ones in coarser tiles are merged into their tiles' level (room for the jets)" } else { "fine ones kept again" }
                    ));
                }
                let job = CtlJob { v, vm, ntile, n_particles, crowded, prev: l.lev.clone(), pins: set_pins, budget: l.budget, w_sub: l.w_sub, misplaced, walls, reach };
                if l.jobs.send(job).is_ok() {
                    l.pending = true;
                    l.pending_chunks = 0;
                    l.started = Some(t0);
                    l.blocked = t0.elapsed().as_secs_f64();
                } else {
                    lost_controller = true;
                }
            }
        }
        if lost_controller {
            log("liquid: AMPM's controller thread is gone: the layout stays as it is");
            lay = None;
        }
        // record the chunk
        let r = unsafe { alloc.Reset().and_then(|_| list.Reset(&alloc, None)) };
        if r.is_err() {
            return fail("command list reset");
        }
        // the newest bricks once the bridge's frame that built them is done, taken and marked busy for this chunk under the
        // lock, before anything of the chunk is recorded (its layout and reload passes bind them too): the bridge picks the buffer it builds into under the same lock, so it never
        // clears and rewrites the bricks this chunk reads. (2026-11-13: taken from the copy made at the loop's top, a buffer
        // the bridge had meanwhile replaced as the newest and begun to rebuild - its map cleared - was read by the chunk as
        // no solid anywhere: the liquid went through her body; the debug layer saw the two queues write it at once)
        let _ = ready;
        if let Ok(mut s) = shared.0.lock() {
            let bdone = unsafe { bridge.GetCompletedValue() };
            if let Some((b, v, from, at)) = s.bricks_ready {
                // (2026-11-17) bricks for the box before it moved: dropped, so the bridge builds the moved box's (it builds
                // none while one is published and not taken - the first game run with the moving box waited on it for good:
                // its particles held for want of solid data, the jets gated, the liquid stopped at 20 mL)
                if from < brick_floor {
                    s.bricks_ready = None;
                } else if bdone >= v && adopted != Some(b) {
                    adopted = Some(b);
                    adopted_from = from;
                    adopted_time = at;
                    stats.bricks_taken += 1;
                }
            }
            if let Some(b) = adopted {
                s.bricks_busy[b] = value + 1;
            }
            s.bricks_adopted = adopted;
        }
        e.set_solid(adopted.map(|b| x.bricks[b].clone()));
        // (2026-11-17) the bricks' age at this chunk's middle: SolidPhiV moves the solid on by its own velocity over it, so the
        // liquid meets her body where it is during the chunk, not where the frame that traced the bricks saw it
        // LIQUID_AMPM_SOLID_LAG=1 turns it on; off by default (2026-11-17, the game's finish with the thrusting loop: the
        // bricks there were 70 - 150 ms old at the chunk - frames of 50 ms, a build every few - where a straight line is no
        // longer where her hips go, at 2 Hz a quarter of a stroke; the offline thrust check, 24 ms, lost none with it, 2 and
        // 11 without; until its age is bounded it stays a switch)
        let lag = if adopted.is_some() && std::env::var("LIQUID_AMPM_SOLID_LAG").is_ok_and(|v| v == "1") {
            (*st + 0.5 * advance - adopted_time).clamp(0.0, 2.0 * MAX_LAG)
        } else {
            0.0
        };
        e.set_solid_lag(lag as f32);
        stats.solid_lag = lag as f32;
        if let Some(q) = stamps.as_ref() {
            unsafe { list.EndQuery(q, D3D12_QUERY_TYPE_TIMESTAMP, 0) };
        }
        if let Some((lev, flat, keep)) = new_layout.as_ref() {
            e.record_set_layout_keep(&list, lev, Some(flat), keep.as_deref());
        }
        if let Some(recs) = reload.as_ref() {
            let n = recs.len().min(e.n_cap as usize);
            e.record_load(&list, &recs[..n], 0);
            stats.full_ml += record_volume(&recs[n..]) * 1e6;
        }
        // the loops' threads: enough for the particles and the listed blocks' nodes (2048 groups for a few hundred
        // particles cost more than their work)
        let want = (e.n_host as u64 + 4096).max(u64::from(stats.blocks) * 64 + 4096).next_power_of_two().clamp(8192, 131072);
        e.set_gst(want as u32);
        // (2026-11-18, the ledger) the game's span whole: with the rate in the liquid's own time what is past the chunk's
        // reach is owed (emit); the half-second clamp lost the rest unaccounted (an engine's making, a stall). Without that
        // rate (LIQUID_AMPM_EMIT_SIM=0, diagnostics) the clamp as before
        let raw = (time - emitted_to.unwrap_or(time)).max(0.0);
        let span = if std::env::var("LIQUID_AMPM_EMIT_SIM").is_ok_and(|v| v == "0") { raw.min(0.5) } else { raw };
        emitted_to = Some(time);
        chunk_no += 1;
        let mut acct = [0.0f64; 2];
        // the store's room, a disc's worth short (a stream's laying rounds a disc up)
        let room = (e.n_cap.saturating_sub(e.n_host) as usize).saturating_sub(64);
        let recs = emit(e, &mut streams, &mut pending, &types, span, advance, &mut seed, Gate { chunk: chunk_no, snap_next: value + 1, bricks_from: adopted_from }, &mut acct, room);
        stats.poured_ml += acct[0] * 1e6;
        stats.outside_ml += acct[1] * 1e6;
        stats.owed_ml = streams.values().map(|s| s.owed * s.last.map_or(0.0, |l| f64::from(l.rate))).sum::<f64>() * 1e6;
        if !recs.is_empty() {
            let room = e.n_cap.saturating_sub(e.n_host) as usize;
            let at = e.n_host;
            let n = recs.len().min(room);
            e.record_load(&list, &recs[..n], at);
            if n < recs.len() {
                let lost = record_volume(&recs[n..]) * 1e6;
                if stats.full_ml <= 0.0 {
                    log(&format!("liquid: AMPM's particle store is full ({} particles): the jets' liquid past it is not laid ({lost:.3} mL this chunk; on the ledger as full)", e.n_cap));
                }
                stats.full_ml += lost;
            }
        }
        // Nothing alive and nothing let out this chunk: nothing to move, so the liquid's clock follows the game instead of
        // the step rule. That rule takes the finest level and the jet's speed (0.43 ms), so with 48 substeps a chunk the
        // clock covered 20 ms of each 47 ms frame and sat up to a tenth of a second behind before the first drop - also
        // while a jet is held for its bricks. Only the clock lagged: record_step was always gated on particles. Decided
        // after the emission, so a chunk that lays particles (a new jet, or a stopped one letting out the time it was held
        // back) always steps them over the reach it was laid for. (2026-11-13: first written before emit() and keyed on
        // no emitter pouring, which left a held-back stream's particles laid with 0 substeps while the clock moved on)
        if e.n_host == 0 {
            n_sub = 0;
            advance = elapsed;
        }
        if e.n_host > 0 {
            for _ in 0..n_sub {
                e.record_step(&list, dt as f32);
            }
        }
        e.record_max_speed(&list);
        // a snapshot buffer the bridge does not read: not the latest, not one still busy
        let bdone = unsafe { bridge.GetCompletedValue() };
        // (not the newest nor the one before: the bridge may take either while this chunk runs)
        let j = (0..SNAPS).find(|&j| Some(j) != latest_snap && Some(j) != prev_snap && snap_busy[j] <= bdone);
        // the requests reach as far as the liquid gets before bricks from them arrive (the chunk, then two or three frames)
        // (2026-11-13: the cap was 0.15 s; at the game's 21 fps the bricks came 0.1 - 0.3 s after their snapshot)
        let lag = (7.0 * frame_dt).clamp(0.06, 0.3) as f32;
        if let Some(j) = j {
            // the emitters' paths (those given now, and the streams still letting out time held back): bricks along a
            // jet before its liquid gets there
            let path = |em: &EmitterInput| -> [f32; 8] {
                let len = (em.dir[0] * em.dir[0] + em.dir[1] * em.dir[1] + em.dir[2] * em.dir[2]).sqrt().max(1e-6);
                let v = [em.dir[0] / len * em.speed + em.vel[0], em.dir[1] / len * em.speed + em.vel[1], em.dir[2] / len * em.speed + em.vel[2]];
                let o = e.p.origin;
                [(f64::from(em.pos[0]) - o[0]) as f32, (f64::from(em.pos[1]) - o[1]) as f32, (f64::from(em.pos[2]) - o[2]) as f32, 0.0, v[0], v[1], v[2], 0.0]
            };
            let mut seeds: Vec<[f32; 8]> = emitters
                .iter()
                .filter(|em| types.get(em.kind.max(0) as usize).is_some_and(|t| t.mpm) && em.speed > 0.0)
                .map(path)
                .collect();
            seeds.extend(streams.values().filter(|s| s.owed > 0.0 && s.seen != chunk_no).filter_map(|s| s.last.as_ref().map(path)));
            seeds.truncate(64);
            e.record_snapshot(&list, &x.snaps[j], lag, 1, &seeds);
        }
        e.record_counters(&list);
        if let (Some(q), Some(rb)) = (stamps.as_ref(), stamp_rb.as_ref()) {
            unsafe {
                list.EndQuery(q, D3D12_QUERY_TYPE_TIMESTAMP, 1);
                list.ResolveQueryData(q, D3D12_QUERY_TYPE_TIMESTAMP, 0, 2, rb, 0);
            }
        }
        // what the next relayout step reads at this chunk's end (past the timestamps: the clock measures the physics), as
        // this thread's wait for the chunk ends, with no round trips of its own: the tile statistics when the clock, asked
        // a chunk ahead with today's speed, says a plan starts next (a wrong guess: one round trip as before); the
        // particles while a plan is out (it may land at any chunk's start)
        stats_carried = e.n_host > 0 && lay.as_ref().is_some_and(|l| !l.pending && l.clock.would_be_due(f64::from(vmax), frame_dt.max(1e-3), 4.0 * h_min, emitting));
        exported = e.n_host > 0 && lay.as_ref().is_some_and(|l| l.pending);
        if dump_dir.is_some() && e.n_host > 0 && *st + advance >= dump_next {
            exported = true;
            dumped = Some(*st + advance);
            dump_next = *st + advance + 1.0 / 30.0;
        }
        if stats_carried {
            let look = lay.as_ref().map_or(0.0, |l| wall_look(l.clock.every_min, frame_dt));
            e.record_tile_stats(&list, look);
        }
        if exported {
            e.record_export(&list);
        }
        last_sub = if e.n_host > 0 { n_sub } else { 0 };
        let _ = unsafe { list.Close() };
        unsafe { queue.ExecuteCommandLists(&[Some(windows::core::Interface::cast(&list).unwrap())]) };
        submitted_at = std::time::Instant::now();
        value += 1;
        let _ = unsafe { queue.Signal(&fence, value) };
        *st += advance;
        stats.substeps = n_sub;
        stats.dt = dt as f32;
        stats.sim_time = *st;
        stats.behind = time - *st;
        stats.chunks += 1;
        if let Ok(mut s) = shared.0.lock() {
            if let Some(j) = j {
                s.prev = s.latest;
                s.latest = Some((j, value));
                s.snap_time[j] = *st;
                prev_snap = latest_snap;
                latest_snap = Some(j);
            }
        }
    }
    wait_fence(&fence, value);
}
