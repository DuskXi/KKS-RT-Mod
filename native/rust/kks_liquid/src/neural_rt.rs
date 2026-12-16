//! (2026-12-06: the neural large-step MPM put in: the 125 ms tier, two-way sync done properly - one step is
//! 125 ms, done badly it stutters - interpolated where it must be) The neural MPM (RTMPM v0.1, tools/liquid_neural/
//! rtmpm_sidecar.py) in place of AMPM's engine: LIQUID_AMPM_NEURAL=1 (or host:port) at the game's start, then the
//! semen's adaptive MPM switched on as for AMPM. The network runs in a process of its own on the same GPU (PyTorch /
//! CUDA); this worker takes AMPM's place behind the same exchange (its snapshots, drawn by the bridge as AMPM's: the
//! splat, the surface, the optics are unchanged) and talks to it over a local socket.
//!
//! Two ways, in time. The liquid is drawn a fixed delay D behind the game's clock (LIQUID_NEURAL_DELAY, 0.2 s), so that
//! everything a window needs is known when it is asked for, and the network has D to answer:
//! - to the network: window k covers [t_k, t_k + W] (W 125 ms); it is asked for as soon as the game's clock passes t_k,
//!   with each jet's exact share of [t_k - W, t_k] (its start and end inside it, from the jets' history frame by frame)
//!   - the network lays that liquid at t_k ahead of the nozzle where it is by then (as the network's own offline tests
//!   did; laid behind the nozzle, on its way out, it met her thigh in the open-legged missionary and the network held the
//!   jet back). The answer: the liquid at t_k, at `caps` - 1 times inside the window and at its end (the network's own
//!   frames: its flow map gives them without more steps);
//! - to the picture, every frame at its display time td = game time - D: the network's liquid between the two frames
//!   round td (15.6 ms apart with 8 a window), linearly; and what left the nozzles since the window's start - not in the
//!   network yet - drawn here on its ballistic path from each jet's history, exactly where the network's next window lays
//!   it (no jump at the hand-over, no 125 ms beat at the nozzle). When the network is late the liquid holds its last frame
//!   (the jets go on drawn), counted as late frames.
//! The network stops (its liquid held) once it is still - no jet, its fastest particle under 1 cm/s for four windows - and
//! starts again at the next jet.
//!
//! The collision geometry, both ways too (12-06: the liquid was not carried through the air by her skin - a lag
//! far longer than the window; that is the two-way sync: the game world's state must reach the network's in time). The
//! export the network started on was her pose at the export; she moved 8 cm (legs 0.5 m) by the finish, and the liquid lay
//! on a body that was no longer there. Now the bridge traces her body (and the male, the futon) round the liquid every few
//! frames into AMPM's solid bricks (LiquidAmpmBricks: phi and the surface's velocity on the network's own lattice, tiles of
//! 4 cells where the liquid is and goes, and along the jets); this worker reads each build back and sends the newest with
//! each window: the network's walls are where she is at the window's start, and the liquid on her skin moves with it
//! (the sidecar: no slip, in the surface's frame). Between the windows and the display delay the builds' velocities carry
//! that liquid on to the game's time now. LIQUID_NEURAL_BODY=0: the export only; LIQUID_NEURAL_CARRY=0: no display carry.

use std::collections::{HashMap, VecDeque};
use std::io::{Read, Write};
use std::net::{SocketAddr, TcpStream};
use std::sync::mpsc;
use std::sync::{Arc, Condvar, Mutex};
use std::time::{Duration, Instant};

use windows::Win32::Graphics::Direct3D12::*;

use super::{wait_fence, Exchange, Shared, BRICKS, H0, LEFT_MARK_BYTES, SNAPS};
use crate::state::{log, EmitterInput};

/// particles a snapshot holds (the network's at 4 mm: 8 uL each, 0.5 L)
const CAP: usize = 65536;
/// the requests' room in the header: the body's bricks round the liquid a build at most (tiles of 4 cells, 16 mm at 4 mm)
const MAXR: u32 = 4096;
const REQ_MAGIC: u32 = 0x5154_524B;
const RESP_MAGIC: u32 = 0x5254_524B;
const RESP_HEAD: usize = 120;
const G: f32 = 9.81;
/// a brick's bytes in the bricks' buffer (128 float4) and as read back / sent (its 125 points' phi and velocity)
const BRICK_QUADS_BYTES: u64 = 128 * 16;
const BRICK_POINTS: usize = 125;
/// (bricks_ready's placeholder: no build wanted - the bridge builds none while it stands, AmpmRuntime::brick_target)
const NO_BUILD: (usize, u64, u64, f64) = (0, u64::MAX, u64::MAX, 0.0);

/// The network's lattice as the game sees it: node (0, 0, 0) in the game's frame, the cell, the cells a side. The bricks'
/// tiles are 4 cells a side on it (the network's node k along z is the game's res_z - 1 - k: its frame is z-negated)
#[derive(Clone, Copy, PartialEq)]
struct Lattice {
    og: [f64; 3],
    dx: f64,
    res: [u32; 3],
}

impl Lattice {
    fn nt(&self) -> [u32; 3] {
        [self.res[0].div_ceil(4), self.res[1].div_ceil(4), self.res[2].div_ceil(4)]
    }
    /// the tile a game-frame point lies in
    fn tile(&self, p: [f32; 3]) -> Option<[i64; 3]> {
        let nt = self.nt();
        let mut t = [0i64; 3];
        for i in 0..3 {
            let g = (f64::from(p[i]) - self.og[i]) / (4.0 * self.dx);
            if !g.is_finite() || g < 0.0 || g >= f64::from(nt[i]) {
                return None;
            }
            t[i] = g.floor() as i64;
        }
        Some(t)
    }
    fn index(&self, t: [i64; 3]) -> Option<u32> {
        let nt = self.nt();
        if (0..3).any(|i| t[i] < 0 || t[i] >= i64::from(nt[i])) {
            return None;
        }
        Some(((t[0] * i64::from(nt[1]) + t[1]) * i64::from(nt[2]) + t[2]) as u32)
    }
}

/// One brick build read back: the game time it was traced at, its tiles, their points (phi, velocity; the game's frame)
struct BrickSet {
    at: f64,
    /// the answer its tiles were wanted for (they cover the liquid where that window left it)
    gen: u64,
    tiles: Arc<Vec<u32>>,
    data: Vec<f32>,
    map: HashMap<u32, u32>,
}

impl BrickSet {
    /// The solid's surface velocity at a game-frame point, trilinear over its brick's points (none where no brick is)
    fn vel(&self, lat: &Lattice, p: [f32; 3]) -> Option<[f32; 3]> {
        let t = lat.tile(p)?;
        let r = *self.map.get(&lat.index(t)?)? as usize;
        let mut i0 = [0usize; 3];
        let mut f = [0f32; 3];
        for i in 0..3 {
            let l = ((f64::from(p[i]) - lat.og[i]) / lat.dx - t[i] as f64 * 4.0).clamp(0.0, 4.0);
            let k = (l.floor() as usize).min(3);
            i0[i] = k;
            f[i] = (l - k as f64) as f32;
        }
        let mut v = [0f32; 3];
        for c in 0..8usize {
            let d = [c >> 2 & 1, c >> 1 & 1, c & 1];
            let w = (0..3).map(|i| if d[i] == 1 { f[i] } else { 1.0 - f[i] }).product::<f32>();
            let q = ((i0[0] + d[0]) * 25 + (i0[1] + d[1]) * 5 + (i0[2] + d[2])) * 4;
            let at = r * BRICK_POINTS * 4 + q;
            for k in 0..3 {
                v[k] += w * self.data[at + 1 + k];
            }
        }
        Some(v)
    }
}

struct Win {
    t0: f64,
    w: f64,
    n: usize,
    nf: usize,
    kind: i32,
    dx: f32,
    vol: f32,
    /// nf frames of n particles (x y z, the game's world)
    frames: Vec<f32>,
    step_ms: f32,
    total_ms: f32,
    active: u32,
    removed: u32,
    vmax: f32,
    round_ms: f64,
    /// whether a jet poured into it
    fed: bool,
    /// the network's lattice (from its answer)
    lat: Option<Lattice>,
    /// the brick points it took this window's body from (0: it kept the last one)
    bricks: u32,
    /// how much of each particle moves with the solid under it, at the window's end (0 in the air, 1 lying on it)
    contact: Vec<f32>,
    /// the particles the network handed on as film since the last answer (32 bytes each: where, its volume, the solid's
    /// normal there, the liquid's type | the layer's thickness << 4 - AMPM's leftovers' entries)
    film: Vec<u8>,
}

enum Reply {
    Window(Win),
    Failed(String),
}

fn rd_u32(b: &[u8], at: usize) -> u32 {
    u32::from_le_bytes(b[at..at + 4].try_into().unwrap())
}
fn rd_f32(b: &[u8], at: usize) -> f32 {
    f32::from_le_bytes(b[at..at + 4].try_into().unwrap())
}
fn rd_f64(b: &[u8], at: usize) -> f64 {
    f64::from_le_bytes(b[at..at + 8].try_into().unwrap())
}

fn parse(b: &[u8], round_ms: f64) -> Result<Win, String> {
    if b.len() < RESP_HEAD || rd_u32(b, 0) != RESP_MAGIC {
        return Err("an answer without its magic".into());
    }
    let n = rd_u32(b, 4) as usize;
    let nf = rd_u32(b, 8) as usize;
    let need = RESP_HEAD + nf * n * 12 + n * 8;
    if b.len() < need || nf < 2 {
        return Err(format!("a short answer ({} bytes of {need})", b.len()));
    }
    let lat = Lattice { og: [rd_f64(b, 72), rd_f64(b, 80), rd_f64(b, 88)], dx: f64::from(rd_f32(b, 32)), res: [rd_u32(b, 96), rd_u32(b, 100), rd_u32(b, 104)] };
    let contact_at = RESP_HEAD + nf * n * 12 + n * 4;
    // (after the contacts, from 12-14: an older sidecar's answer ends there)
    let film = if b.len() >= need + 4 {
        let k = (rd_u32(b, need) as usize).min((b.len() - need - 4) / 32);
        b[need + 4..need + 4 + k * 32].to_vec()
    } else {
        Vec::new()
    };
    Ok(Win {
        lat: (lat.res.iter().all(|&r| r > 0) && lat.dx > 0.0).then_some(lat),
        bricks: rd_u32(b, 108),
        contact: (0..n).map(|i| rd_f32(b, contact_at + i * 4)).collect(),
        n,
        nf,
        kind: rd_u32(b, 12) as i32,
        t0: rd_f64(b, 16),
        w: rd_f64(b, 24),
        dx: rd_f32(b, 32),
        vol: rd_f32(b, 36),
        step_ms: rd_f32(b, 40),
        total_ms: rd_f32(b, 44),
        active: rd_u32(b, 48),
        removed: rd_u32(b, 60),
        vmax: rd_f32(b, 68),
        frames: (0..nf * n * 3).map(|i| rd_f32(b, RESP_HEAD + i * 4)).collect(),
        round_ms,
        fed: false,
        film,
    })
}

/// The socket's side: one request at a time, blocking, on a thread of its own (the worker never waits on the network)
fn client(addr: SocketAddr, rx: mpsc::Receiver<(Vec<u8>, bool)>, tx: mpsc::Sender<Reply>) {
    let mut conn: Option<TcpStream> = None;
    while let Ok((req, fed)) = rx.recv() {
        if conn.is_none() {
            conn = TcpStream::connect_timeout(&addr, Duration::from_millis(300)).ok();
            if let Some(c) = conn.as_ref() {
                let _ = c.set_nodelay(true);
                let _ = c.set_read_timeout(Some(Duration::from_secs(30)));
                log(&format!("liquid: the neural MPM's process answered at {addr}"));
            }
        }
        let Some(c) = conn.as_mut() else {
            let _ = tx.send(Reply::Failed(format!("no neural MPM process at {addr} (tools/liquid_neural/rtmpm_sidecar.py)")));
            continue;
        };
        let t = Instant::now();
        let r = (|| -> std::io::Result<Vec<u8>> {
            c.write_all(&(req.len() as u32).to_le_bytes())?;
            c.write_all(&req)?;
            let mut len = [0u8; 4];
            c.read_exact(&mut len)?;
            let mut body = vec![0u8; u32::from_le_bytes(len) as usize];
            c.read_exact(&mut body)?;
            Ok(body)
        })();
        match r {
            Ok(body) => {
                let ms = t.elapsed().as_secs_f64() * 1e3;
                let _ = tx.send(match parse(&body, ms) {
                    Ok(mut w) => {
                        w.fed = fed;
                        Reply::Window(w)
                    }
                    Err(e) => Reply::Failed(e),
                });
            }
            Err(e) => {
                conn = None;
                let _ = tx.send(Reply::Failed(format!("the neural MPM's socket: {e}")));
            }
        }
    }
}

/// A jet's part of [t0 - W, t0]: its input (the frame nearest the middle of its part) and its part's start and end
/// relative to t0 (both in [-W, 0])
struct Share {
    e: EmitterInput,
    a: f32,
    b: f32,
}

#[allow(clippy::too_many_arguments)]
#[allow(clippy::too_many_arguments)]
fn request(seq: u32, t0: f64, w: f64, caps: u32, clear: bool, gravity: f32, kill: f32, jets: &[Share], body: Option<&BrickSet>, gap: Option<&[f32]>, drops: &[[f32; 4]]) -> Vec<u8> {
    let nb = body.map_or(0, |s| s.tiles.len());
    let mut b = Vec::with_capacity(48 + jets.len() * 64 + 12 + nb * (4 + BRICK_POINTS * 16));
    b.extend_from_slice(&REQ_MAGIC.to_le_bytes());
    b.extend_from_slice(&seq.to_le_bytes());
    b.extend_from_slice(&t0.to_le_bytes());
    b.extend_from_slice(&w.to_le_bytes());
    b.extend_from_slice(&caps.to_le_bytes());
    b.extend_from_slice(&(u32::from(clear) | if body.is_some() { 2 } else { 0 } | if gap.is_some() { 4 } else { 0 } | if drops.is_empty() { 0 } else { 8 }).to_le_bytes());
    b.extend_from_slice(&gravity.to_le_bytes());
    b.extend_from_slice(&kill.to_le_bytes());
    b.extend_from_slice(&(jets.len() as u32).to_le_bytes());
    b.extend_from_slice(&0u32.to_le_bytes());
    for j in jets {
        let e = &j.e;
        b.extend_from_slice(&e.id.to_le_bytes());
        b.extend_from_slice(&e.kind.to_le_bytes());
        for v in e.pos.iter().chain(e.dir.iter()) {
            b.extend_from_slice(&v.to_le_bytes());
        }
        for v in [e.rate, e.speed, e.spread] {
            b.extend_from_slice(&v.to_le_bytes());
        }
        for v in e.vel {
            b.extend_from_slice(&v.to_le_bytes());
        }
        b.extend_from_slice(&j.a.to_le_bytes());
        b.extend_from_slice(&j.b.to_le_bytes());
    }
    // the body now: the bricks' tiles and their points (phi, velocity), as traced
    if let Some(s) = body {
        b.extend_from_slice(&(nb as u32).to_le_bytes());
        b.extend_from_slice(&s.at.to_le_bytes());
        for (r, t) in s.tiles.iter().enumerate() {
            b.extend_from_slice(&t.to_le_bytes());
            for v in &s.data[r * BRICK_POINTS * 4..(r + 1) * BRICK_POINTS * 4] {
                b.extend_from_slice(&v.to_le_bytes());
            }
        }
    }
    // the time skipped since the last window ended (it started late): how far the solid under each of its particles moved
    // meanwhile (the game's frame, the particles in the order of that window's answer)
    if let Some(d) = gap {
        b.extend_from_slice(&((d.len() / 3) as u32).to_le_bytes());
        for v in d {
            b.extend_from_slice(&v.to_le_bytes());
        }
    }
    // (flag 8) the drops the films gathered: where (the world), the volume
    if !drops.is_empty() {
        b.extend_from_slice(&(drops.len() as u32).to_le_bytes());
        for v in drops.iter().flatten() {
            b.extend_from_slice(&v.to_le_bytes());
        }
    }
    b
}

/// The tiles whose bricks the next window wants: round the liquid where it is at the newest window's end and where it
/// goes in the next (its velocity there, gravity), and along each jet's path over two windows; one tile more each way
/// (the network's stencil and its CCD reach a cell or two past a particle). The nearest first when there are too many
fn want_tiles(lat: &Lattice, w: Option<&Win>, jets: &[EmitterInput], window: f64) -> Vec<u32> {
    let mut set: std::collections::HashSet<u32> = std::collections::HashSet::new();
    // (each point's tiles within two cells of it - the network's stencil and CCD reach -, not all 27 round its own: b1
    // wanted 3400 - 4065 tiles of the 4096 a build holds, the rest dropped by index)
    let reach = (2.0 * lat.dx) as f32;
    let mark = |p: [f32; 3], set: &mut std::collections::HashSet<u32>| {
        for d in 0..8usize {
            let q = [
                p[0] + if d & 4 != 0 { reach } else { -reach },
                p[1] + if d & 2 != 0 { reach } else { -reach },
                p[2] + if d & 1 != 0 { reach } else { -reach },
            ];
            if let Some(i) = lat.tile(q).and_then(|t| lat.index(t)) {
                set.insert(i);
            }
        }
    };
    let wf = window as f32;
    if let Some(w) = w {
        let last = &w.frames[(w.nf - 1) * w.n * 3..w.nf * w.n * 3];
        let prev = &w.frames[(w.nf - 2) * w.n * 3..(w.nf - 1) * w.n * 3];
        let k = (w.nf - 1) as f32 / w.w as f32;
        for i in 0..w.n {
            let x = [last[i * 3], last[i * 3 + 1], last[i * 3 + 2]];
            let v = [(x[0] - prev[i * 3]) * k, (x[1] - prev[i * 3 + 1]) * k, (x[2] - prev[i * 3 + 2]) * k];
            mark(x, &mut set);
            for s in [0.5 * wf, wf] {
                mark([x[0] + v[0] * s, x[1] + v[1] * s - 0.5 * G * s * s, x[2] + v[2] * s], &mut set);
            }
        }
    }
    let mut jet_set: std::collections::HashSet<u32> = std::collections::HashSet::new();
    for e in jets.iter().filter(|e| e.rate > 0.0 && e.speed > 0.0) {
        let len = (e.dir[0] * e.dir[0] + e.dir[1] * e.dir[1] + e.dir[2] * e.dir[2]).sqrt().max(1e-6);
        let u = [e.dir[0] / len * e.speed + e.vel[0], e.dir[1] / len * e.speed + e.vel[1], e.dir[2] / len * e.speed + e.vel[2]];
        let step = (4.0 * lat.dx as f32 / e.speed.max(0.05)).max(0.004);
        let mut s = 0.0f32;
        // (12-13: half a second of each jet's path at least - at a finish's start the first liquid reached her belly
        // 0.14 s after it left, before a build had her there)
        while s <= (2.0 * wf).max(0.5) {
            mark([e.pos[0] + u[0] * s, e.pos[1] + u[1] * s - 0.5 * G * s * s, e.pos[2] + u[2] * s], &mut jet_set);
            s += step;
        }
    }
    if set.len() + jet_set.len() <= MAXR as usize || set.union(&jet_set).count() <= MAXR as usize {
        set.extend(jet_set);
        let mut v: Vec<u32> = set.into_iter().collect();
        v.sort_unstable();
        return v;
    }
    // More tiles than a build holds (12-13: a finish of 80 mL spread over her and the seat wanted more than 4096 in nearly
    // every build, and the cut by index - x first - left her far side and the seat beside her without solids for good:
    // the liquid that reached her belly was on the seat within 2 s). The jets' path in every build; the rest in turns, a
    // build starting where the one before stopped - the network's side keeps what was traced where it was traced until
    // its tile comes again, so every tile is there after a few builds
    static TOLD: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);
    static TURN: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);
    let mut v: Vec<u32> = jet_set.iter().copied().collect();
    v.sort_unstable();
    v.truncate(MAXR as usize);
    let mut rest: Vec<u32> = set.into_iter().filter(|t| !jet_set.contains(t)).collect();
    rest.sort_unstable();
    if !TOLD.swap(true, std::sync::atomic::Ordering::Relaxed) {
        log(&format!("liquid: the neural MPM wants the body's bricks in {} tiles, a build holds {MAXR}: the jets' in each, the rest in turns (once)", v.len() + rest.len()));
    }
    let room = MAXR as usize - v.len();
    let at = TURN.load(std::sync::atomic::Ordering::Relaxed) % rest.len().max(1);
    v.extend(rest.iter().cycle().skip(at).take(room.min(rest.len())));
    TURN.store(at + room, std::sync::atomic::Ordering::Relaxed);
    v.sort_unstable();
    v
}

/// How far the solid under a point moved over [lo, hi]: its velocity in each brick build read back, over the time until
/// the next (the first from lo on; the newest until hi)
fn solid_path(sets: &VecDeque<Arc<BrickSet>>, lat: &Lattice, p: [f32; 3], lo: f64, hi: f64) -> [f32; 3] {
    let mut d = [0f32; 3];
    for (k, s) in sets.iter().enumerate() {
        // (the oldest build stands for at most a window before it: b1 - the liquid 20 s behind - was carried 20 s on
        // one build's velocity, a sheet over her belly)
        let a = if k == 0 { lo.max(s.at - 0.125) } else { s.at.max(lo) };
        let b = sets.get(k + 1).map_or(hi, |n| n.at.min(hi));
        if b <= a {
            continue;
        }
        if let Some(v) = s.vel(lat, p) {
            for i in 0..3 {
                d[i] += v[i] * (b - a) as f32;
            }
        }
    }
    d
}

/// Each jet's history: its input at each frame it was on (game time)
type History = HashMap<i32, VecDeque<(f64, EmitterInput)>>;

/// Each jet's share of [lo, hi] from its history: on from its first frame there (or lo, if it was on before) to its last
/// (or hi, if it is on after)
fn shares(hist: &History, lo: f64, hi: f64) -> Vec<Share> {
    let mut out = Vec::new();
    for h in hist.values() {
        let inside: Vec<&(f64, EmitterInput)> = h.iter().filter(|(t, _)| *t > lo && *t <= hi).collect();
        if inside.is_empty() {
            // on before and after with no frame inside (a long frame): the whole span
            let before = h.iter().rev().find(|(t, _)| *t <= lo);
            let after = h.iter().any(|(t, _)| *t > hi);
            if let (Some((_, e)), true) = (before, after) {
                out.push(Share { e: *e, a: (lo - hi) as f32, b: 0.0 });
            }
            continue;
        }
        let first = inside[0].0;
        let last = inside[inside.len() - 1].0;
        let a = if h.iter().any(|(t, _)| *t <= lo) { lo } else { first };
        let b = if h.iter().any(|(t, _)| *t > hi) { hi } else { last };
        if b <= a {
            continue;
        }
        let mid = 0.5 * (a + b);
        let e = inside.iter().min_by(|x, y| (x.0 - mid).abs().partial_cmp(&(y.0 - mid).abs()).unwrap_or(std::cmp::Ordering::Equal)).unwrap().1;
        out.push(Share { e, a: (a - hi) as f32, b: (b - hi) as f32 });
    }
    out
}

fn make_buffer(dev: &ID3D12Device5, bytes: u64, upload: bool) -> Option<ID3D12Resource> {
    let heap = D3D12_HEAP_PROPERTIES { Type: if upload { D3D12_HEAP_TYPE_UPLOAD } else { D3D12_HEAP_TYPE_DEFAULT }, ..Default::default() };
    let flags = if upload { D3D12_RESOURCE_FLAG_NONE } else { D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS };
    let desc = crate::system::buffer_desc(bytes, flags);
    let state = if upload { D3D12_RESOURCE_STATE_GENERIC_READ } else { D3D12_RESOURCE_STATE_COMMON };
    let mut out: Option<ID3D12Resource> = None;
    unsafe { dev.CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, state, None, &mut out) }.ok()?;
    out
}

/// The particle records being written (a snapshot's: world position, the radius of a sphere of its volume, no velocity -
/// at the frame's time already -, kind and level)
struct Out<'a> {
    dst: &'a mut [u8],
    count: usize,
    lowest: f32,
}

impl Out<'_> {
    fn push(&mut self, p: [f32; 3], r: f32, kl: u32) {
        if self.count >= CAP || !(p[0].is_finite() && p[1].is_finite() && p[2].is_finite()) {
            return;
        }
        self.lowest = self.lowest.min(p[1]);
        let o = self.count * 32;
        for (q, v) in [p[0], p[1], p[2], r, 0.0, 0.0, 0.0].iter().enumerate() {
            self.dst[o + q * 4..o + q * 4 + 4].copy_from_slice(&v.to_le_bytes());
        }
        self.dst[o + 28..o + 32].copy_from_slice(&kl.to_le_bytes());
        self.count += 1;
    }
}

/// The network's liquid at td from window `w`: between the frames round td; what lies on a solid carried on with it from
/// td to the game's time now (`carry`: the solid's motion over that time from the brick builds - the liquid is drawn D
/// behind the game's clock, her body is not: liquid on her skin moved with it, not left where her skin was D ago)
fn network_particles(w: &Win, td: f64, r: f32, kl: u32, carry: Option<(&VecDeque<Arc<BrickSet>>, &Lattice, f64)>, out: &mut Out) {
    let caps = (w.nf - 1) as f64;
    let u = ((td - w.t0) / w.w).clamp(0.0, 1.0) * caps;
    let k = (u.floor() as usize).min(w.nf - 2);
    let f = (u - k as f64) as f32;
    let a = &w.frames[k * w.n * 3..(k + 1) * w.n * 3];
    let b = &w.frames[(k + 1) * w.n * 3..(k + 2) * w.n * 3];
    for i in 0..w.n {
        let mut p = [a[i * 3] + (b[i * 3] - a[i * 3]) * f, a[i * 3 + 1] + (b[i * 3 + 1] - a[i * 3 + 1]) * f, a[i * 3 + 2] + (b[i * 3 + 2] - a[i * 3 + 2]) * f];
        if let (Some((sets, lat, now)), Some(&c)) = (carry, w.contact.get(i)) {
            if c > 0.01 {
                let d = solid_path(sets, lat, p, td, now);
                for q in 0..3 {
                    p[q] += c * d[q];
                }
            }
        }
        out.push(p, r, kl);
    }
}

/// What the jets let out in (lo, td] - not in the network yet - on its ballistic path at td: a particle of volume `vol`
/// each, spread evenly over the time each jet was on (as the network's next window will lay it). A frame's input holds
/// until the jet's next frame; a jet's last frame for one frame's time (`frame`) unless it is on now. (2026-12-06, the
/// ghosting - the last frame of a jet that had stopped held until the display time: the stream drawn on
/// after it stopped, a stale second arc beside the new jet)
fn jet_particles(hist: &History, now_on: &[i32], frame: f64, lo: f64, td: f64, vol: f32, r: f32, level: u32, out: &mut Out) {
    if td <= lo {
        return;
    }
    for (id, h) in hist {
        let fr: Vec<&(f64, EmitterInput)> = h.iter().collect();
        let on = now_on.contains(id);
        let mut carry = 0.0f64;
        for (i, (t, e)) in fr.iter().enumerate() {
            let t_next = fr.get(i + 1).map_or(if on { td } else { t + frame }, |x| x.0).min(td);
            let a = t.max(lo);
            if t_next <= a || e.rate <= 0.0 || e.speed <= 0.0 {
                continue;
            }
            let n_f = f64::from(e.rate) * (t_next - a) / f64::from(vol) + carry;
            let n = n_f.floor() as usize;
            carry = n_f - n as f64;
            let len = (e.dir[0] * e.dir[0] + e.dir[1] * e.dir[1] + e.dir[2] * e.dir[2]).sqrt().max(1e-6);
            let u = [e.dir[0] / len * e.speed + e.vel[0], e.dir[1] / len * e.speed + e.vel[1], e.dir[2] / len * e.speed + e.vel[2]];
            let kl = (e.kind.max(0) as u32 & 0xFF) | (level << 8);
            for j in 0..n {
                let tau = a + (j as f64 + 0.5) * (t_next - a) / n as f64;
                let s = (td - tau) as f32;
                out.push([e.pos[0] + u[0] * s, e.pos[1] + u[1] * s - 0.5 * G * s * s, e.pos[2] + u[2] * s], r, kl);
            }
        }
    }
}

pub(super) fn worker(dev: ID3D12Device5, fence: ID3D12Fence, bridge: ID3D12Fence, shared: Arc<(Mutex<Shared>, Condvar)>, addr_text: String) {
    let fail = |why: &str| {
        log(&format!("liquid: the neural MPM stopped: {why}"));
        if let Ok(mut s) = shared.0.lock() {
            s.failed = true;
        }
    };
    let addr: SocketAddr = if addr_text.contains(':') { addr_text.parse().unwrap_or_else(|_| "127.0.0.1:47613".parse().unwrap()) } else { "127.0.0.1:47613".parse().unwrap() };
    let env_f = |k: &str, d: f64| std::env::var(k).ok().and_then(|v| v.trim().parse::<f64>().ok()).unwrap_or(d);
    let window = env_f("LIQUID_NEURAL_WINDOW", 0.125).clamp(0.015625, 0.25);
    let caps = env_f("LIQUID_NEURAL_CAPS", 8.0).clamp(1.0, 32.0) as u32;
    // (12-13: run ahead by default, to offset the delay; after a delay the time is run back in, to the wall
    // clock) A window is asked for `lead` before the game's clock reaches its start - the jets' share up to the frame it
    // is asked at (the rest comes with the next window), the body carried on by the builds' velocities in the network's
    // process - and the liquid is drawn that much nearer to the game's time. A window that comes late is followed at once
    // by the next from where it ended (the network runs faster than the game: 1.4 - 1.9x here), the display catching up
    // at up to twice the game's pace; the game's time is skipped only when the liquid is more than `max_lag` behind
    let lead = env_f("LIQUID_NEURAL_LEAD", 0.0625).clamp(0.0, 0.25);
    let max_lag = env_f("LIQUID_NEURAL_MAX_LAG", 1.5).clamp(0.0, 10.0);
    let delay = env_f("LIQUID_NEURAL_DELAY", (0.2 - lead).max(0.05)).clamp(0.0, 2.0);
    // (each window's start and the game time its jets' shares ran to: the picture draws what left the nozzles since)
    let mut poured_marks: VecDeque<(f64, f64)> = VecDeque::new();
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
    // the exchange as AMPM's: four snapshots (header, the tiles that want the body's bricks, the particles, the leftovers'
    // room); the bricks' buffers small until the network's lattice is known (then made for it, the exchange anew)
    let part_at = (256 + MAXR as u64 * 4).div_ceil(16) * 16;
    let snap_bytes = part_at + CAP as u64 * 32 + crate::ampm::LEFT_CAP * 32;
    let brick_bytes = 4096u64;
    let rb_bytes = MAXR as u64 * BRICK_QUADS_BYTES;
    let made: Option<(Vec<ID3D12Resource>, Vec<ID3D12Resource>, ID3D12Resource, Vec<ID3D12Resource>, ID3D12Resource)> = (|| {
        let snaps = (0..SNAPS).map(|_| make_buffer(&dev, snap_bytes, false)).collect::<Option<Vec<_>>>()?;
        let bricks = (0..BRICKS).map(|_| make_buffer(&dev, brick_bytes, false)).collect::<Option<Vec<_>>>()?;
        let left = make_buffer(&dev, LEFT_MARK_BYTES, false)?;
        let ups = (0..SNAPS).map(|_| make_buffer(&dev, snap_bytes, true)).collect::<Option<Vec<_>>>()?;
        let heap = D3D12_HEAP_PROPERTIES { Type: D3D12_HEAP_TYPE_READBACK, ..Default::default() };
        let desc = crate::system::buffer_desc(rb_bytes, D3D12_RESOURCE_FLAG_NONE);
        let mut rb: Option<ID3D12Resource> = None;
        unsafe { dev.CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_COPY_DEST, None, &mut rb) }.ok()?;
        Some((snaps, bricks, left, ups, rb?))
    })();
    let Some((snaps, bricks, left_mark, ups, rb)) = made else {
        return fail("no buffers");
    };
    let mut rb_ptr: *mut std::ffi::c_void = std::ptr::null_mut();
    if unsafe { rb.Map(0, None, Some(&mut rb_ptr)) }.is_err() || rb_ptr.is_null() {
        return fail("the bricks' readback would not map");
    }
    let rb_ptr = rb_ptr as *const f32;
    let mut mapped: Vec<*mut u8> = Vec::new();
    for u in &ups {
        let mut p: *mut std::ffi::c_void = std::ptr::null_mut();
        if unsafe { u.Map(0, None, Some(&mut p)) }.is_err() || p.is_null() {
            return fail("an upload buffer would not map");
        }
        mapped.push(p.cast());
    }
    let mut x = Arc::new(Exchange {
        snaps: snaps.try_into().unwrap_or_else(|_| unreachable!()),
        bricks: bricks.try_into().unwrap_or_else(|_| unreachable!()),
        left_mark,
        map_quads: 1,
        max_requests: MAXR,
        capacity: CAP as u32,
    });
    if let Ok(mut s) = shared.0.lock() {
        s.exchange = Some(x.clone());
        // (a set published and never taken: the bridge builds no bricks, AmpmRuntime::brick_target)
        s.bricks_ready = Some(NO_BUILD);
        s.bricks_adopted = None;
    }
    let (tx_req, rx_req) = mpsc::channel::<(Vec<u8>, bool)>();
    let (tx_rep, rx_rep) = mpsc::channel::<Reply>();
    let _ = std::thread::Builder::new().name("kks_liquid neural socket".into()).spawn(move || client(addr, rx_req, tx_rep));
    log(&format!(
        "liquid: the neural MPM (RTMPM) in place of AMPM's engine: its process at {addr}, windows of {:.1} ms, {caps} frames a window, \
         the liquid drawn {:.0} ms behind the game's clock between them, the jets' newest liquid on its path",
        window * 1e3,
        delay * 1e3
    ));

    let mut value = 0u64;
    let mut last_tick = 0u64;
    let mut wins: VecDeque<Win> = VecDeque::new();
    let mut hist: History = HashMap::new();
    let mut pending = false;
    let mut next_t0: Option<f64> = None;
    let mut seq = 0u32;
    let mut clear_next = false;
    let mut retry_at = Instant::now();
    let mut failed_logged = false;
    let (mut late_frames, mut frames, mut done_windows) = (0u64, 0u64, 0u64);
    let mut still = 0u32;
    let mut ms_hist: Vec<f64> = Vec::new();
    let mut vol = 8e-9f32;
    let mut level = 1u32;
    let mut kind = 0i32;
    let mut last_time = f64::NAN;
    let mut td_state = f64::NAN;
    let mut td_prev_game = 0.0f64;
    let mut frame_dt = 1.0 / 60.0;
    // (12-06, two-way sync: the game world's state must reach the network's in time) the body round the liquid
    // from the bridge's ray-traced bricks (LiquidAmpmBricks, as AMPM's): the tiles wanted in every snapshot's header, each
    // build read back as soon as its frame is done, the newest sent with each window; the builds' velocities carry the
    // liquid on her skin from the display time to now
    let mut lat: Option<Lattice> = None;
    let mut tiles_now: Arc<Vec<u32>> = Arc::new(Vec::new());
    let mut tiles_time = f64::NEG_INFINITY;
    let mut tiles_dirty = false;
    let mut snap_tiles: VecDeque<(u64, Arc<Vec<u32>>, u64)> = VecDeque::new();
    let mut rb_pending: Option<(u64, Arc<Vec<u32>>, f64, u64)> = None;
    // (12-06, b3: behind the game, each window was asked for the moment the one before answered, with the newest build -
    // its tiles wanted round the liquid two windows back; liquid that had moved on had no solid under it and fell through
    // her and the floor) the answers counted, the tiles' answer, when the last came: a window waits for a build of its
    // own liquid's tiles, 60 ms at most
    let (mut reply_gen, mut tiles_gen, mut reply_at) = (0u64, 0u64, f64::NEG_INFINITY);
    let mut waited_for_body = 0u64;
    let mut adopted_v = 0u64;
    // (2026-12-14) what the network handed on as film: the ring the bridge reads (LiquidAmpmLeftovers), every snapshot
    // carrying all of it and the count so far
    let left_cap = crate::ampm::LEFT_CAP as usize;
    let mut left_ring = vec![0u8; left_cap * 32];
    let (mut left_count, mut left_logged) = (0u32, 0u32);
    let mut left_reports = 0u32; // (kind bit 12: the network's own liquid reported lying there, not handed on)
    let mut drops_taken = 0u64;
    let mut sets: VecDeque<Arc<BrickSet>> = VecDeque::new();
    let (mut sets_read, mut sent_with, mut age_sum) = (0u64, 0u64, 0.0f64);
    let mut body_sent_at = f64::NEG_INFINITY;
    let carry_on = std::env::var("LIQUID_NEURAL_CARRY").map_or(true, |v| v != "0");
    // the jets' share of the next window runs from the last one's start; windows that started late (the network slower than
    // the game) and the game time they skipped
    let mut poured_to: Option<f64> = None;
    let (mut jumps, mut jumped) = (0u64, 0.0f64);
    let mut body_on = std::env::var("LIQUID_NEURAL_BODY").map_or(true, |v| v != "0");
    loop {
        let (time, emitters, kill, gravity, clear) = {
            let Ok(mut s) = shared.0.lock() else { return };
            while s.tick == last_tick && !s.stop {
                s = match shared.1.wait(s) {
                    Ok(g) => g,
                    Err(_) => return,
                };
            }
            if s.stop {
                break;
            }
            last_tick = s.tick;
            let c = std::mem::take(&mut s.clear) | std::mem::take(&mut s.reset);
            s.pour.clear();
            (s.time, s.emitters.clone(), s.kill_height, s.gravity, c)
        };
        if last_time.is_finite() && time > last_time {
            frame_dt = 0.8 * frame_dt + 0.2 * (time - last_time).min(0.1);
        }
        last_time = time;
        // the jets' history (frame by frame), three seconds of it
        for e in emitters.iter().filter(|e| e.rate > 0.0 && e.speed > 0.0) {
            hist.entry(e.id).or_default().push_back((time, *e));
            kind = e.kind;
        }
        for h in hist.values_mut() {
            while h.front().is_some_and(|(t, _)| *t < time - 10.0) {
                h.pop_front();
            }
        }
        hist.retain(|_, h| !h.is_empty());
        // the network's answers
        while let Ok(r) = rx_rep.try_recv() {
            pending = false;
            match r {
                Reply::Window(w) => {
                    failed_logged = false;
                    for e in w.film.chunks_exact(32) {
                        let at = (left_count as usize % left_cap) * 32;
                        left_ring[at..at + 32].copy_from_slice(e);
                        left_count = left_count.wrapping_add(1);
                        if e[29] & 0x10 != 0 {
                            left_reports = left_reports.wrapping_add(1);
                        }
                    }
                    let handed = left_count.wrapping_sub(left_reports);
                    if handed >= left_logged + 256 || (handed > left_logged && done_windows % 32 == 0) {
                        log(&format!("liquid: neural: {handed} particles ({:.2} mL) handed on as film so far ({left_reports} reports of lying liquid beside)", f64::from(handed) * f64::from(w.vol) * 1e6));
                        left_logged = handed;
                    }
                    ms_hist.push(w.round_ms);
                    done_windows += 1;
                    vol = w.vol;
                    level = ((f64::from(w.dx) / H0).log2().round().max(0.0) as u32).min(3);
                    still = if !w.fed && w.vmax < 0.01 { still + 1 } else { 0 };
                    if done_windows % 8 == 1 || still == 4 {
                        let mut h = ms_hist.clone();
                        h.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
                        let med = h.get(h.len() / 2).copied().unwrap_or(0.0);
                        log(&format!(
                            "liquid: neural window {done_windows} at {:.3} s: {} particles ({:.2} mL), {} active voxels, fastest {:.3} m/s; the network \
                             {:.1} ms (its process {:.1} ms, the round trip {:.1} ms; median {med:.1} ms over {} windows: {:.2}x real time), {} removed; \
                             frames drawn late {late_frames} of {frames}; the body: {} tiles wanted, {sets_read} builds read, {sent_with} windows sent one \
                             (traced {:.0} ms before on average; frames a window waited for its own: {waited_for_body}), {} brick points in this one, {} particles on a solid; {jumps} windows started late                              ({jumped:.2} s of the game's time skipped){}",
                            w.t0,
                            w.n,
                            w.n as f64 * f64::from(w.vol) * 1e6,
                            w.active,
                            w.vmax,
                            w.step_ms,
                            w.total_ms,
                            w.round_ms,
                            h.len(),
                            w.w * 1e3 / med.max(1e-3),
                            w.removed,
                            tiles_now.len(),
                            age_sum / sent_with.max(1) as f64 * 1e3,
                            w.bricks,
                            w.contact.iter().filter(|&&c| c > 0.5).count(),
                            if still == 4 { "; still: the network rests until the next jet" } else { "" }
                        ));
                    }
                    // the lattice known: the bricks' buffers made for it, the exchange anew (the bridge takes it at its next
                    // frame; the snapshots are the same buffers)
                    if body_on && w.lat.is_some() && lat != w.lat {
                        let l = w.lat.unwrap();
                        let nt = l.nt();
                        let map_quads = (u64::from(nt[0]) * u64::from(nt[1]) * u64::from(nt[2]) * 4).div_ceil(16);
                        let bytes = map_quads * 16 + u64::from(MAXR) * BRICK_QUADS_BYTES;
                        let made = (0..BRICKS).map(|_| make_buffer(&dev, bytes, false)).collect::<Option<Vec<_>>>();
                        if let Some(b) = made {
                            x = Arc::new(Exchange {
                                snaps: x.snaps.clone(),
                                bricks: b.try_into().unwrap_or_else(|_| unreachable!()),
                                left_mark: x.left_mark.clone(),
                                map_quads: map_quads as u32,
                                max_requests: MAXR,
                                capacity: CAP as u32,
                            });
                            if let Ok(mut s) = shared.0.lock() {
                                s.exchange = Some(x.clone());
                                s.bricks_ready = Some(NO_BUILD);
                                s.bricks_adopted = None;
                                s.bricks_busy = [0; BRICKS];
                            }
                            rb_pending = None;
                            sets.clear();
                            snap_tiles.clear();
                            lat = Some(l);
                            log(&format!(
                                "liquid: the neural MPM's body from the game: the bridge's bricks on its lattice ({} x {} x {} tiles of {:.0} mm, {:.0} MB a buffer)",
                                nt[0],
                                nt[1],
                                nt[2],
                                4.0 * l.dx * 1e3,
                                bytes as f64 / 1048576.0
                            ));
                        } else {
                            log("liquid: the neural MPM: no buffers for the body's bricks - it keeps the export");
                            body_on = false;
                        }
                    }
                    tiles_dirty = true;
                    reply_gen += 1;
                    reply_at = time;
                    if !clear_next {
                        wins.push_back(w);
                    }
                }
                Reply::Failed(e) => {
                    next_t0 = None;
                    retry_at = Instant::now() + Duration::from_secs(1);
                    if !failed_logged {
                        log(&format!("liquid: the neural MPM: {e} - trying again every second"));
                        failed_logged = true;
                    }
                }
            }
        }
        if clear {
            wins.clear();
            hist.clear();
            next_t0 = None;
            clear_next = true;
            still = 0;
            poured_to = None;
            // (the network places its lattice again round the next pour when it has no export: asked for anew)
            lat = None;
            tiles_now = Arc::new(Vec::new());
            sets.clear();
            body_sent_at = f64::NEG_INFINITY;
        }
        // a brick build's copy done: read back (its points, 125 of each brick's 128 quads)
        if let Some((v, tiles, at, gen)) = rb_pending.as_ref() {
            if unsafe { fence.GetCompletedValue() } >= *v {
                let nb = tiles.len();
                let mut data = Vec::with_capacity(nb * BRICK_POINTS * 4);
                for r in 0..nb {
                    let src = unsafe { std::slice::from_raw_parts(rb_ptr.add(r * 512), BRICK_POINTS * 4) };
                    data.extend_from_slice(src);
                }
                let map = tiles.iter().enumerate().map(|(r, t)| (*t, r as u32)).collect();
                sets.push_back(Arc::new(BrickSet { at: *at, gen: *gen, tiles: tiles.clone(), data, map }));
                sets_read += 1;
                while sets.len() > 2 && sets[1].at < time - delay - 4.0 * window {
                    sets.pop_front();
                }
                rb_pending = None;
            }
        }
        // the tiles the next window wants (a new answer, or the jets as they go: 50 ms)
        if let Some(l) = lat.as_ref().filter(|_| body_on) {
            if tiles_dirty || time - tiles_time > 0.05 || time < tiles_time {
                tiles_now = Arc::new(want_tiles(l, wins.back(), &emitters, window));
                tiles_time = time;
                tiles_dirty = false;
                tiles_gen = reply_gen;
            }
        }
        let jet_now = !emitters.is_empty() && emitters.iter().any(|e| e.rate > 0.0 && e.speed > 0.0);
        // a new start: the first window starts one window after the jets' first frame (its liquid: that window's)
        if next_t0.is_none() && (jet_now || clear_next) && Instant::now() >= retry_at {
            // (the jets on now: the history keeps ten seconds, an old jet's frames are not this start)
            let first = hist
                .iter()
                .filter(|(id, _)| emitters.iter().any(|e| e.id == **id && e.rate > 0.0 && e.speed > 0.0))
                .filter_map(|(_, h)| h.front().map(|f| f.0))
                .fold(time, f64::min);
            next_t0 = Some(first + window);
            poured_to = None;
            still = 0;
            // (a pour's start with no lattice yet - the network places it round the jet when it has no export -: asked
            // for at once with no liquid, so that the bridge traces the body round the jet before the first window)
            if body_on && lat.is_none() && !pending && jet_now {
                let probe: Vec<Share> = emitters.iter().filter(|e| e.rate > 0.0 && e.speed > 0.0).map(|e| Share { e: *e, a: 0.0, b: 0.0 }).collect();
                let req = request(seq, first, window, caps, clear_next, gravity, kill, &probe, None, None, &[]);
                if tx_req.send((req, false)).is_ok() {
                    pending = true;
                    seq = seq.wrapping_add(1);
                    clear_next = false;
                }
            }
        }
        // the next window once the game's clock has passed its start: every jet's share of the window before it is known
        if let Some(t0_due) = next_t0 {
            // (12-13: the network's process keeps the body traced before - a window waits for a build only while there is
            // none at all; waiting for one of its own liquid's tiles held 407 windows of a finish back, up to 60 ms each,
            // and 740 of 1849 frames were drawn late with the network at 1.6x real time)
            let body_fresh = !body_on || lat.is_none() || !sets.is_empty() || time - reply_at > 0.06;
            if !pending && time + lead >= t0_due && Instant::now() >= retry_at && !body_fresh {
                waited_for_body += 1;
            }
            if !pending && time + lead >= t0_due && Instant::now() >= retry_at && body_fresh {
                // (12-06, b1: the network at 0.5 - 0.64x real time with 30 - 40 mL beside the game - its windows posted one
                // after the other from where the last ended, its liquid fell 20 s behind the game's clock in a minute, and
                // the body under it with it: "a lag far longer than the window") A window due before the display time
                // starts at the display time instead: the liquid goes on from where it was (nothing poured is lost: the
                // jets' share runs from the last window's start), its own flow slower than the game's while the network
                // cannot keep up, but on her body as it is now
                // (12-13: with a network faster than the game the time is run back in instead - the next window from where
                // the last ended, at once -, and skipped only past `max_lag`)
                let t0 = if time - delay - t0_due > max_lag { time - delay } else { t0_due };
                if t0 > t0_due {
                    jumps += 1;
                    jumped += t0 - t0_due;
                }
                let jets = shares(&hist, poured_to.unwrap_or(t0 - window).min(t0 - 1e-6), t0);
                let fed = !jets.is_empty();
                let live = wins.back().is_some_and(|w| w.n > 0) && still < 4;
                // (2026-12-14) the drops the films gathered since the last window: the network's again (a resting network wakes)
                let drops = shared.0.lock().map(|mut s| std::mem::take(&mut s.film_drops)).unwrap_or_default();
                if !drops.is_empty() {
                    drops_taken += drops.len() as u64;
                    log(&format!("liquid: neural: {} drops gathered from the films handed to the network ({drops_taken} so far)", drops.len()));
                }
                if fed || live || clear_next || wins.is_empty() || !drops.is_empty() {
                    if fed || !drops.is_empty() {
                        still = 0;
                    }
                    // the body: the newest build not sent yet. (12-13, v0.2: its process keeps what was traced before
                    // where it was traced; "none older than a window" left three exchanges in a row without a body at a
                    // finish's start while the network ran behind, and the first jets fell through her)
                    let body = sets.back().filter(|s| body_on && s.at > body_sent_at).cloned();
                    if let Some(b) = body.as_ref() {
                        body_sent_at = b.at;
                        sent_with += 1;
                        age_sum += time - b.at;
                    }
                    // (12-06, the offline check with late windows: the liquid on a moving floor moved 0.25 m where the floor
                    // moved 0.52 - the time skipped carried nothing) the skipped time's motion of the solid under each
                    // particle the last window left lying on one, from the builds read meanwhile
                    let gap = match (wins.back(), lat.as_ref()) {
                        (Some(lw), Some(l)) if carry_on && !sets.is_empty() && t0 > lw.t0 + lw.w + 1e-3 && lw.n > 0 && !clear_next => {
                            let last = &lw.frames[(lw.nf - 1) * lw.n * 3..lw.nf * lw.n * 3];
                            let mut d = vec![0f32; lw.n * 3];
                            for i in 0..lw.n {
                                let c = lw.contact.get(i).copied().unwrap_or(0.0);
                                if c > 0.01 {
                                    let m = solid_path(&sets, l, [last[i * 3], last[i * 3 + 1], last[i * 3 + 2]], lw.t0 + lw.w, t0);
                                    for q in 0..3 {
                                        d[i * 3 + q] = c * m[q];
                                    }
                                }
                            }
                            Some(d)
                        }
                        _ => None,
                    };
                    let req = request(seq, t0, window, caps, clear_next, gravity, kill, &jets, body.as_deref(), gap.as_deref(), &drops);
                    if tx_req.send((req, fed)).is_ok() {
                        pending = true;
                        // (a window asked for ahead of the clock has the jets up to this frame: the next one's share
                        // goes on from here)
                        poured_to = Some(t0.min(time));
                        poured_marks.push_back((t0, t0.min(time)));
                        while poured_marks.len() > 64 {
                            poured_marks.pop_front();
                        }
                        next_t0 = Some(t0 + window);
                        seq = seq.wrapping_add(1);
                        clear_next = false;
                    }
                } else {
                    next_t0 = None; // (still and no jet: the network rests)
                }
            }
        }
        // the frame: the liquid at the display time
        // The display time: D behind the game's clock, but never past the liquid the network has given (while it owes
        // more) and never skipping: when the network is late the liquid waits where it is, and when its windows come it
        // goes on from there, a quarter faster than the game until it is D behind again. (2026-12-06: there
        // was ghosting - held at the last window's end and then put at the game's time at once, the liquid jumped over
        // the windows that came late: a planning pass of the network, 0.5 - 2 s, and the pool on her belly was somewhere
        // else in the next frame)
        let target = time - delay;
        let owed = next_t0.is_some() || pending;
        let limit = match wins.back() {
            Some(l) if owed => l.t0 + l.w,
            Some(_) => f64::INFINITY,
            None => next_t0.map_or(f64::INFINITY, |t| if pending || owed { t } else { f64::INFINITY }),
        };
        let step = if td_state.is_finite() { (time - td_prev_game).clamp(0.0, 0.1) } else { 0.0 };
        td_prev_game = time;
        let mut td = if td_state.is_finite() {
            let behind = target - td_state;
            let rate = if behind > 0.01 { 1.0 + (behind / 0.25).clamp(0.25, 1.0) } else { 1.0 };
            (td_state + step * rate).min(target)
        } else {
            target
        };
        if td > limit {
            td = limit.max(td_state.min(target));
            late_frames += 1;
        }
        if clear {
            td = target;
        }
        td_state = td;
        if wins.is_empty() && hist.is_empty() && !clear {
            continue;
        }
        frames += 1;
        // a window that started late (the network behind): from the end of the one before straight to its start - the
        // liquid is where it was (the window goes on from it), only the clock skips the time the network could not give
        if wins.len() > 1 && td >= wins[0].t0 + wins[0].w - 1e-6 && wins[1].t0 > td && wins[1].t0 <= target {
            td = wins[1].t0;
            td_state = td;
        }
        while wins.len() > 1 && wins[1].t0 <= td {
            wins.pop_front();
        }
        let shown = wins.iter().rev().find(|w| w.t0 <= td);
        let bdone = unsafe { bridge.GetCompletedValue() };
        let Some(j) = ({
            let Ok(s) = shared.0.lock() else { return };
            (0..SNAPS).find(|&j| Some(j) != s.latest.map(|l| l.0) && Some(j) != s.prev.map(|l| l.0) && s.snap_busy[j] <= bdone)
        }) else {
            continue;
        };
        // the upload slot's last copy done (each copy waited for below), then the records written in place
        let dst = unsafe { std::slice::from_raw_parts_mut(mapped[j], snap_bytes as usize) };
        let r = (3.0 * vol / (4.0 * std::f32::consts::PI)).cbrt();
        let mut out = Out { dst: &mut dst[part_at as usize..], count: 0, lowest: f32::INFINITY };
        let mut n_all = 0usize;
        // the network's liquid, and what left the jets since the window it shows began (since the first window's own
        // start before there is one)
        let from = match shown {
            Some(w) => {
                let kl = (w.kind.max(0) as u32 & 0xFF) | (level << 8);
                let carry = lat.as_ref().filter(|_| carry_on && !sets.is_empty()).map(|l| (&sets, l, time));
                network_particles(w, td.min(w.t0 + w.w), r, kl, carry, &mut out);
                n_all = w.n;
                poured_marks.iter().rev().find(|(t, _)| (*t - w.t0).abs() < 1e-9).map_or(w.t0, |(_, p)| *p)
            }
            None => next_t0.map_or(td, |t| t - window),
        };
        let _ = kind;
        let now_on: Vec<i32> = emitters.iter().filter(|e| e.rate > 0.0 && e.speed > 0.0).map(|e| e.id).collect();
        jet_particles(&hist, &now_on, frame_dt, from, td, vol, r, level, &mut out);
        let (count, lowest) = (out.count, out.lowest);
        let mut head = [0u32; 16];
        head[0] = count as u32;
        head[2] = MAXR;
        head[7] = (H0 as f32).to_bits();
        head[8] = 1;
        head[9] = 1;
        head[10] = 1;
        // the tiles that want the body's bricks (on the network's lattice: its origin, its cell, its tiles)
        let want = lat.as_ref().filter(|_| body_on && !tiles_now.is_empty());
        if let Some(l) = want {
            head[1] = tiles_now.len() as u32;
            for i in 0..3 {
                head[4 + i] = (l.og[i] as f32).to_bits();
            }
            head[7] = (l.dx as f32).to_bits();
            let nt = l.nt();
            head[8..11].copy_from_slice(&nt);
            for (k, t) in tiles_now.iter().enumerate() {
                let at = 256 + k * 4;
                dst[at..at + 4].copy_from_slice(&t.to_le_bytes()); // (level 0 in bits 28 - 31)
            }
        }
        head[11] = count as u32;
        head[12] = left_count;
        head[13] = (part_at + CAP as u64 * 32) as u32;
        let ring_at = (part_at + CAP as u64 * 32) as usize;
        dst[ring_at..ring_at + left_ring.len()].copy_from_slice(&left_ring);
        for (q, v) in head.iter().enumerate() {
            dst[q * 4..q * 4 + 4].copy_from_slice(&v.to_le_bytes());
        }
        let bytes = part_at + count as u64 * 32;
        // the newest brick build once its frame is done (and the last one read back): taken (the bridge builds the next into
        // the other buffer) and copied out with this snapshot; builds wanted only while there are tiles
        let mut adopt: Option<(usize, Arc<Vec<u32>>, f64, u64)> = None;
        if let Ok(mut s) = shared.0.lock() {
            if let Some((b, v, from, at)) = s.bricks_ready {
                if v != u64::MAX && v > adopted_v && bdone >= v && rb_pending.is_none() {
                    if let Some((_, t, g)) = snap_tiles.iter().find(|(sv, _, _)| *sv == from) {
                        if !t.is_empty() && lat.is_some() {
                            adopt = Some((b, t.clone(), at, *g));
                            s.bricks_busy[b] = value + 1;
                        }
                    }
                    // (taken even when it is of no use - its snapshot's tiles forgotten -: the bridge builds no other
                    // while one stands published and not taken)
                    s.bricks_adopted = Some(b);
                    adopted_v = v;
                }
            }
            let placeholder = s.bricks_ready.is_some_and(|r| r.1 == u64::MAX);
            let waiting = s.bricks_ready.is_some_and(|r| r.1 != u64::MAX && r.1 > adopted_v);
            if want.is_some() && placeholder {
                s.bricks_ready = None;
            } else if want.is_none() && !waiting && !placeholder {
                s.bricks_ready = Some(NO_BUILD);
                s.bricks_adopted = None;
            }
        }
        wait_fence(&fence, value);
        let ok = unsafe { alloc.Reset().and_then(|_| list.Reset(&alloc, None)) };
        if ok.is_err() {
            return fail("command list reset");
        }
        unsafe {
            list.CopyBufferRegion(&x.snaps[j], 0, &ups[j], 0, bytes);
            if left_count > 0 {
                list.CopyBufferRegion(&x.snaps[j], ring_at as u64, &ups[j], ring_at as u64, left_ring.len() as u64);
            }
            if let Some((b, t, _, _)) = adopt.as_ref() {
                list.CopyBufferRegion(&rb, 0, &x.bricks[*b], u64::from(x.map_quads) * 16, t.len() as u64 * BRICK_QUADS_BYTES);
            }
            let _ = list.Close();
            queue.ExecuteCommandLists(&[Some(windows::core::Interface::cast(&list).unwrap())]);
        }
        value += 1;
        let _ = unsafe { queue.Signal(&fence, value) };
        if let Some((_, t, at, g)) = adopt {
            rb_pending = Some((value, t, at, g));
        }
        snap_tiles.push_back((value, if want.is_some() { tiles_now.clone() } else { Arc::new(Vec::new()) }, tiles_gen));
        while snap_tiles.len() > 16 {
            snap_tiles.pop_front();
        }
        if let Ok(mut s) = shared.0.lock() {
            s.prev = s.latest;
            s.latest = Some((j, value));
            // (the bridge moves a snapshot's particles on by their velocity to the frame's time: none here, they are at it)
            s.snap_time[j] = time;
            s.particle_volume = vol;
            let st = &mut s.stats;
            st.particles = (n_all + count.saturating_sub(n_all)) as u32;
            st.volume = count as f64 * f64::from(vol);
            st.lowest = lowest;
            st.sim_time = td;
            st.behind = time - td;
            st.dt = window as f32;
            st.substeps = caps;
            st.chunks = done_windows;
            st.chunk_ms = ms_hist.last().copied().unwrap_or(0.0);
        }
    }
    wait_fence(&fence, value);
    drop(tx_req);
}
