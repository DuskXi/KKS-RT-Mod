//! What the C# side sets (main thread) and the render thread reads: one mutex over all of it ([`shared`]); what the render
//! thread publishes for the C# side: atomics ([`PUBLISHED`]). The bridge's log and memory ledger callbacks.

use std::collections::{HashMap, HashSet};
use std::ffi::{c_char, c_void, CString};
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicPtr, AtomicU32, AtomicUsize, Ordering};
use std::sync::{LazyLock, Mutex, MutexGuard};

use crate::gpu::{counter, MAX_BOXES, MAX_EMITTERS, MAX_PROFILES, MAX_SUBSTEPS, MAX_TYPES};

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Settings {
    pub enabled: bool,
    pub capacity: u32,
    pub spacing: f32,     // m
    pub substep_hz: f32,  // the solver backend experiment: 120 Hz lets a resting column sink (+44 % density)
    pub max_substeps: u32,
    pub iterations: u32,
    pub boundary: bool,   // the solid surfaces count in the density (LiquidWalls)
    pub viscosity_iterations: u32,
    pub debug: bool,
    pub debug_by_type: bool, // the debug points in their liquid's debug colour (else by state)
    pub debug_through: bool, // the debug points a solid hides drawn too (dimmed)
    pub inside_length: f32, // m
    pub contact_frames: f32,
    pub kill_radius: f32, // m round the camera
    pub kill_height: f32, // m
    pub relaxation: f32,
    pub omega: f32,
    pub verify: bool,
    pub wetness: bool, // P1: the wetness atlas
    pub film: bool,    // P1b: the films flow and bead on the atlas
    pub tier: u32,     // the bridge's VRAM tier: 0 high, 1 medium (12 GB), 2 low (8 GB); see TIER_LIMITS
    pub fine_spacing: f32,  // m: the fine layer (section 16)
    pub fine_capacity: u32,
    pub surface: bool,        // P2: the liquid's surface for Unity to composite (section 15)
    pub surface_divisor: u32, // P2: its texels per side against the depth's: 1, 2, 4 (0: the tier's)
    pub gravity: f32,         // m/s2 down (9.81; the checks set 0 for a weightless drop, design section 63)
    pub ampm: bool,           // (section 85) the MPM liquids on AMPM, the adaptive MPM (its worker, a compute queue of its own)
    pub ampm_leak_y: f32,     // (diagnostics) [Liquid] Debug AMPM leak height: 0 off
}

impl Default for Settings {
    fn default() -> Settings {
        Settings {
            enabled: true,
            capacity: 65536,
            spacing: 0.005,
            substep_hz: 480.0,
            max_substeps: 16,
            iterations: 3,
            boundary: true,
            viscosity_iterations: 8,
            debug: false,
            debug_by_type: false,
            debug_through: false,
            inside_length: 0.1,
            contact_frames: 30.0,
            kill_radius: 200.0,
            kill_height: -50.0,
            relaxation: 0.05,
            omega: 0.8,
            verify: false,
            wetness: true,
            film: true,
            tier: 0,
            fine_spacing: 0.0015,
            fine_capacity: 65536,
            surface: true,
            surface_divisor: 0,
            gravity: 9.81,
            ampm: false,
            ampm_leak_y: 0.0,
        }
    }
}

impl Settings {
    /// RTB_LiquidSettings: [0] on, [1] capacity, [2] spacing (m), [3] substeps per second, [4] most substeps a frame,
    /// [5] solver iterations, [6] viscosity iterations, [7] debug points (0 off, 1 coloured by state, 2 by liquid type; + 4
    /// the ones a solid hides drawn too), [8] inside test length (m), [9] frames a contact
    /// is kept, [10] kill radius (m), [11] kill height (m), [12] constraint relaxation, [13] Jacobi omega, [14] verify,
    /// [15] (optional) the VRAM tier, [16] (optional) the wetness atlas on, [17] (optional) the solid surfaces count in the
    /// density, [18] (optional, P1b) the films flow, [19] (optional) the fine layer's spacing (mm, 0.25 - 2.5: the game sends 1 - 2.5, the offline runs finer), [20] (optional)
    /// its most particles, [21] (optional, P2) the liquid's surface on, [22] (optional) its size against the depth's (1 full,
    /// 2 half, 4 a quarter; 0 the tier's), [23] (optional) gravity (m/s2 down; 9.81: the checks' weightless drops set 0).
    /// None: fewer than 15 values, or one of the first 15 not finite (nothing changes then).
    pub fn from_values(v: &[f32]) -> Option<Settings> {
        if v.len() < 15 || v[..15].iter().any(|x| !x.is_finite()) {
            return None;
        }
        let optional = |i: usize| v.get(i).copied().filter(|x| x.is_finite());
        Some(Settings {
            enabled: v[0] > 0.5,
            capacity: v[1].clamp(1024.0, 1048576.0) as u32,
            spacing: v[2].clamp(0.002, 0.05),
            substep_hz: v[3].clamp(30.0, 960.0),
            max_substeps: v[4].clamp(1.0, MAX_SUBSTEPS as f32) as u32,
            iterations: v[5].clamp(2.0, 10.0) as u32, // 1 cannot hold a resting liquid
            viscosity_iterations: v[6].clamp(0.0, 32.0) as u32,
            debug: (v[7].round() as i32) & 3 != 0,
            debug_by_type: (v[7].round() as i32) & 3 == 2,
            debug_through: (v[7].round() as i32) & 4 != 0,
            inside_length: v[8].clamp(0.0, 0.5),
            contact_frames: v[9].clamp(0.0, 15.0),
            kill_radius: v[10].max(1.0),
            kill_height: v[11],
            relaxation: v[12].clamp(0.0, 10.0),
            omega: v[13].clamp(0.05, 0.95),
            verify: v[14] > 0.5,
            tier: optional(15).map_or(0, |t| t.clamp(0.0, 2.0) as u32),
            wetness: optional(16).is_none_or(|w| w > 0.5),
            boundary: optional(17).is_none_or(|b| b > 0.5),
            film: optional(18).is_none_or(|f| f > 0.5),
            fine_spacing: optional(19).map_or(0.0015, |mm| mm.clamp(0.25, 2.5) * 0.001),
            fine_capacity: optional(20).map_or(65536, |n| n.clamp(1024.0, 262144.0) as u32),
            surface: optional(21).is_none_or(|x| x > 0.5),
            surface_divisor: optional(22).map_or(0, |d| match d as u32 { 1 => 1, 2 => 2, 4 => 4, _ => 0 }),
            gravity: optional(23).map_or(9.81, |g| g.clamp(0.0, 100.0)),
            ampm: optional(24).is_some_and(|x| x > 0.5),
            ampm_leak_y: optional(25).unwrap_or(0.0),
        })
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct LiquidType {
    pub density: f32,        // kg/m3 (water at 20 C, measured)
    pub mu0: f32,            // Pa s
    pub mu_inf: f32,
    pub shear_time: f32,     // Cross K (s); 0 Newtonian
    pub shear_exponent: f32, // Cross n
    pub surface_tension: f32, // N/m
    pub colour: [f32; 3],
    pub film: f32,        // P1: 0 the atlas' clear film channel, 1 the turbid one
    pub evaporation: f32, // P1: um/s
    pub spacing: f32,     // m: the particle spacing it asks for (0: the scene's); FINE_SPACING_MOST or less: the fine layer
    pub yield_stress: f32, // Pa (0 none): a Bingham liquid (a gel) does not flow below it (design section 17)
    pub solids: f32,       // its non-volatile part, a volume fraction: what a film of it leaves when it dries (0 water)
    pub shear_modulus: f32,    // Pa (0 none): a gel's elastic network (design section 62)
    pub relaxation_time: f32,  // s (0: its stress does not fade)
    pub breaking_stress: f32,  // Pa (0: it never breaks)
    pub coagulation_time: f32, // s: the network grows as 1 - e^(-age / t) after the particle is made (0: at once; section 72)
    pub mpm: bool,             // section 75: the MPM solver moves it, not the particle layers
}

impl Default for LiquidType {
    fn default() -> LiquidType {
        LiquidType {
            density: 998.2,
            mu0: 1.002e-3,
            mu_inf: 1.002e-3,
            shear_time: 0.0,
            shear_exponent: 1.0,
            surface_tension: 0.0728,
            colour: [0.25, 0.55, 1.0],
            film: 0.0,
            evaporation: 0.05,
            spacing: 0.0,
            yield_stress: 0.0,
            solids: 0.0,
            shear_modulus: 0.0,
            relaxation_time: 0.0,
            breaking_stress: 0.0,
            coagulation_time: 0.0,
            mpm: false,
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Wetting {
    pub advancing: f32,  // degrees
    pub receding: f32,
    pub capacity: f32,   // L/m2 (P1)
    pub sorptivity: f32, // mm/sqrt(s) (P1)
    pub dry_rate: f32,   // um/s of what it soaked up (P1)
    pub porosity: f32,
    pub anisotropy: f32, // along u over along v (P1b: the film's spreading)
    pub slip: f32,       // Navier slip length (m; 0 no slip): the attached layer's wall shear (section 18)
}

impl Default for Wetting {
    fn default() -> Wetting {
        Wetting { advancing: 80.0, receding: 50.0, capacity: 0.0, sorptivity: 0.0, dry_rate: 0.0, porosity: 0.0, anisotropy: 1.0, slip: 0.0 }
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct EmitterInput {
    pub id: i32,
    pub kind: i32,
    pub pos: [f32; 3],
    pub dir: [f32; 3],
    pub rate: f32,   // m3/s
    pub speed: f32,  // m/s
    pub spread: f32, // degrees, the cone's half angle
    pub vel: [f32; 3],
    pub spacing: f32, // m: the particle spacing it asks for (0: its liquid type's)
    pub duration: f32, // s of simulated time it emits from its first frame (0: until it is removed)
}

#[derive(Clone, Debug, Default)]
pub struct Commit {
    pub frame: i32,
    pub time: f64,
    pub emitters: Vec<EmitterInput>,
    pub boxes: Vec<f32>, // 6 per box
}

impl Commit {
    /// RTB_LiquidCommit: emitters 16 floats each (id, type, position, direction, rate (L/s), speed (m/s), spread
    /// (degrees), the emitter's velocity, the particle spacing it asks for (mm; 0 its type's), 1 unused), boxes 6 floats
    /// each (min, max). Emitters or boxes with a value that is
    /// not finite are left out. None: a bad frame or time.
    pub fn from_values(frame: i32, time: f64, emitters: &[f32], boxes: &[f32]) -> Option<Commit> {
        if frame < 0 || !time.is_finite() {
            return None;
        }
        let mut c = Commit { frame, time, ..Commit::default() };
        for e in emitters.chunks_exact(16).take(MAX_EMITTERS) {
            if e[..14].iter().any(|x| !x.is_finite()) {
                continue;
            }
            c.emitters.push(EmitterInput {
                id: e[0] as i32,
                kind: e[1] as i32,
                pos: [e[2], e[3], e[4]],
                dir: [e[5], e[6], e[7]],
                rate: e[8].clamp(0.0, 20.0) * 0.001, // L/s -> m3/s
                speed: e[9].clamp(0.0, 40.0),
                spread: e[10],
                vel: [e[11], e[12], e[13]],
                spacing: if e[14].is_finite() { e[14].clamp(0.0, 50.0) * 0.001 } else { 0.0 },
                duration: if e[15].is_finite() { e[15].max(0.0) } else { 0.0 },
            });
        }
        for b in boxes.chunks_exact(6).take(MAX_BOXES) {
            if b.iter().all(|x| x.is_finite()) {
                c.boxes.extend_from_slice(b);
            }
        }
        Some(c)
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct SurfaceRequest {
    pub mesh: i32,
    pub u0: f32,
    pub v0: f32,
    pub u1: f32,
    pub v1: f32,
    pub clear: f32,
    pub turbid: f32,
    pub age: i32,
}

/// Everything the C# side sets, and what the render thread hands back under the same lock (the rectangles)
pub struct Shared {
    pub settings: Settings,
    pub types: [LiquidType; MAX_TYPES],
    pub wetting: [Wetting; MAX_PROFILES],
    pub mesh_density: HashMap<i32, (f32, f32)>, // lq_set_mesh_density: its uv cover, its rectangle's scale
    pub mesh_flags: HashMap<i32, i32>,        // bit 0 solid; bits 8-12 wetting profile, bit 13 the profile is set
    pub mesh_records: HashMap<i32, u32>,      // the last frame's tables: records each mesh id had (what the liquid collides with)
    /// (design section 54) a picture of the liquid's world asked for (centre, the characters' and the room's half extents
    /// in metres, a cell's size in texels), and the last one made: its size, RGBA8 texels, and the records it showed
    pub world_request: Option<([f32; 3], f32, f32, u32)>,
    pub world_result: Option<(u32, u32, Vec<u32>, Vec<[i32; 8]>)>,
    pub material_profiles: HashMap<i32, i32>, // material id -> wetting profile
    /// (2026-11-17) the meshes whose pose this frame is a jump, not motion (lq_surface_jumps)
    pub surface_jumps: HashSet<i32>,
    pub commits: [Commit; 16],
    pub clear_requested: bool,
    /// (2026-11-18, lq_reset) the clear and more: the wetness atlas, the ledger, the liquid's clocks, what the frames before
    /// read back, the AMPM worker's seed - everything as a scene just entered has it (a new process has it already)
    pub reset_requested: bool,
    // P1: the rectangles for Unity (mesh id, uv scale xy / offset zw in the atlas, uv set)
    pub rect_ids: Vec<i32>,
    pub rect_st: Vec<f32>,
    pub rect_uv_sets: Vec<i32>,
    pub surface_requests: Vec<SurfaceRequest>, // DepositSurface, waiting for the next frame
    // P2: lights 0 - 3 as Unity's shaders have them (12 floats each: position or the direction towards it + type, colour +
    // range, spot forward + cos of half its angle), for the liquid surface's shadow rays
    pub lights: [[f32; 4]; 12],
    pub light_count: u32,
}

impl Default for Shared {
    fn default() -> Shared {
        Shared {
            settings: Settings::default(),
            types: [LiquidType::default(); MAX_TYPES],
            wetting: [Wetting::default(); MAX_PROFILES],
            mesh_density: HashMap::new(),
            mesh_flags: HashMap::new(),
            mesh_records: HashMap::new(),
            world_request: None,
            world_result: None,
            material_profiles: HashMap::new(),
            surface_jumps: HashSet::new(),
            commits: std::array::from_fn(|_| Commit { frame: -1, ..Commit::default() }),
            clear_requested: true,
            reset_requested: false,
            rect_ids: Vec::new(),
            rect_st: Vec::new(),
            rect_uv_sets: Vec::new(),
            surface_requests: Vec::new(),
            lights: [[0.0; 4]; 12],
            light_count: 0,
        }
    }
}

impl Shared {
    /// RTB_LiquidSetType: [0] density (kg/m3), [1] mu0 (Pa s), [2] mu-infinity, [3] Cross K (s; 0 Newtonian), [4] Cross
    /// n, [5] surface tension (N/m), [6 - 9] unused (were the XSPH factor, a lifetime, a splash Weber number and restitution:
    /// method settings, not the liquid's; the engine derives them, design section 23), [10 - 12] debug colour, (optional)
    /// [13] the atlas film channel (0 clear, 1 turbid), [14] evaporation, (optional) [15] the particle spacing it asks for (mm; 0 the scene's), (optional) [16] yield stress (Pa; 0 none), (optional) [17] solids (the non-volatile volume
    /// fraction: what a dried film leaves; 0 none)
    pub fn set_type(&mut self, index: i32, v: &[f32]) {
        if index < 0 || index as usize >= MAX_TYPES || v.len() < 13 || v[..13].iter().any(|x| !x.is_finite()) {
            return;
        }
        let t = &mut self.types[index as usize];
        t.density = v[0];
        t.mu0 = v[1];
        t.mu_inf = v[2];
        t.shear_time = v[3];
        t.shear_exponent = v[4];
        t.surface_tension = v[5];
        t.colour = [v[10], v[11], v[12]];
        if v.len() > 14 && v[13].is_finite() && v[14].is_finite() {
            t.film = v[13];
            t.evaporation = v[14];
        }
        t.spacing = v.get(15).copied().filter(|x| x.is_finite()).map_or(0.0, |mm| mm.clamp(0.0, 50.0) * 0.001);
        t.yield_stress = v.get(16).copied().filter(|x| x.is_finite()).map_or(0.0, |pa| pa.clamp(0.0, 10000.0));
        t.solids = v.get(17).copied().filter(|x| x.is_finite()).map_or(0.0, |f| f.clamp(0.0, 1.0));
        // (design section 62) [18] shear modulus (Pa), [19] relaxation time (s), [20] breaking stress (Pa)
        let pos = |at: usize, most: f32| v.get(at).copied().filter(|x| x.is_finite()).map_or(0.0, |x| x.clamp(0.0, most));
        t.shear_modulus = pos(18, 1.0e6);
        t.relaxation_time = pos(19, 1.0e6);
        t.breaking_stress = pos(20, 1.0e6);
        // (design section 72) [21] the network's coagulation time (s)
        t.coagulation_time = pos(21, 1.0e6);
        // (design section 75) [22] 1: the MPM solver moves it
        t.mpm = pos(22, 1.0) > 0.5;
    }

    /// RTB_LiquidSetWetting: [0] advancing contact angle (degrees), [1] receding, [2] capacity (L/m2), [3] sorptivity
    /// (mm/sqrt s), (optional) [4] dry rate (um/s), [5] porosity, [6] spread anisotropy, (optional) [7] slip length (um)
    pub fn set_wetting(&mut self, index: i32, v: &[f32]) {
        if index < 0 || index as usize >= MAX_PROFILES || v.len() < 4 || v[..4].iter().any(|x| !x.is_finite()) {
            return;
        }
        let w = &mut self.wetting[index as usize];
        w.advancing = v[0];
        w.receding = v[1].min(v[0]);
        w.capacity = v[2];
        w.sorptivity = v[3];
        if v.len() > 6 && v[4..7].iter().all(|x| x.is_finite()) {
            w.dry_rate = v[4];
            w.porosity = v[5];
            w.anisotropy = v[6];
        }
        if let Some(um) = v.get(7).copied().filter(|x| x.is_finite()) {
            w.slip = um.clamp(0.0, 10000.0) * 1e-6;
        }
    }

    /// flags: bit 0 a closed (solid) mesh (the body, the face: inside it is pushed out); bit 1 not a solid for the liquid at
    /// all (a character the user hid: design section 46, the rays pass through it); profile >= 0: its wetting profile
    pub fn set_mesh(&mut self, mesh: i32, flags: i32, profile: i32) {
        if mesh == 0 {
            return;
        }
        if self.mesh_flags.len() > 65536 {
            self.mesh_flags.clear();
        }
        let mut value = flags & 0xFF;
        if profile >= 0 {
            value |= ((profile & 31) << 8) | 0x2000;
        }
        self.mesh_flags.insert(mesh, value);
    }

    pub fn set_material(&mut self, material: i32, profile: i32) {
        if material == 0 {
            return;
        }
        if self.material_profiles.len() > 65536 {
            self.material_profiles.clear();
        }
        if profile < 0 {
            self.material_profiles.remove(&material);
        } else {
            self.material_profiles.insert(material, profile & 31);
        }
    }

    /// RTB_LiquidLights: lights 0 - 3, 12 floats each (as _KKSU_LightPos, _KKSU_LightColor, _KKSU_LightSpot); fewer than 12
    /// or not finite: that light and the ones after it are left out
    pub fn set_lights(&mut self, v: &[f32]) {
        let mut n = 0;
        for (i, light) in v.chunks_exact(12).take(4).enumerate() {
            if light.iter().any(|x| !x.is_finite()) {
                break;
            }
            for k in 0..3 {
                self.lights[i * 3 + k].copy_from_slice(&light[k * 4..k * 4 + 4]);
            }
            n = i as u32 + 1;
        }
        self.light_count = n;
    }

    pub fn commit(&mut self, c: Commit) {
        let at = (c.frame as u32 % 16) as usize;
        self.commits[at] = c;
    }

    /// RTB_LiquidDepositSurface: 0 queued, -1 bad values, -2 too many waiting
    pub fn deposit_surface(&mut self, mesh: i32, u0: f32, v0: f32, u1: f32, v1: f32, clear: f32, turbid: f32) -> i32 {
        if [u0, v0, u1, v1, clear, turbid].iter().any(|x| !x.is_finite()) || mesh == 0 {
            return -1;
        }
        // (2026-12-14) a negative clear film: `turbid` is dry residue to add (a kept trace written back, LiquidTraces.cs:
        // thousands of small rectangles, 512 a frame)
        let residue = clear < 0.0;
        let waiting = self.surface_requests.iter().filter(|r| (r.clear < 0.0) == residue).count();
        if waiting >= if residue { 16384 } else { 64 } {
            return -2;
        }
        self.surface_requests.push(SurfaceRequest { mesh, u0, v0, u1, v1, clear: if residue { -1.0 } else { clear.min(10000.0) }, turbid: turbid.min(10000.0), age: 0 });
        0
    }
}

static SHARED: LazyLock<Mutex<Shared>> = LazyLock::new(|| Mutex::new(Shared::default()));

/// The shared state; a panic elsewhere while holding it does not lock the C# side out
pub fn shared() -> MutexGuard<'static, Shared> {
    SHARED.lock().unwrap_or_else(|e| e.into_inner())
}

/// What the render thread publishes for the C# side
/// RTB_LiquidGetStats' counts: the GPU's counters (both layers together), then substeps last frame (the coarse layer's),
/// frames simulated, active, unused, video memory (KB), system memory (KB), the fine layer's living particles and its
/// substeps last frame, the liquid type the wetness atlas' turbid film is
pub const STAT_COUNT: usize = counter::COUNT + 18;
/// why the liquid ran this frame (bits, LiquidSystem.cs prints them): 1 / 2 the coarse / fine layer's emitters, 4 a clear,
/// 8 surface deposits waiting, 16 drops from films waiting, 32 / 64 coarse / fine particles alive, 128 films, 256 debug points
pub const STAT_BUSY: usize = counter::COUNT + 3;
pub const STAT_FINE_ALIVE: usize = counter::COUNT + 6;
pub const STAT_FINE_STEPS: usize = counter::COUNT + 7;
/// the liquid type the wetness atlas' turbid film is (the turbid type emitted last; the clear film is water's, type 0):
/// the C# side gives the materials drawing the films its optics (_KKSU_WetFilm*)
pub const STAT_TURBID: usize = counter::COUNT + 8;
/// the simulated time so far, in 0.1 ms ticks (31 bits, wrapping): what the substeps covered, not the game's clock (a frame
/// the host fell behind on covers less). Emitters' durations count it (design section 41); LiquidApi.SimulationTime
pub const STAT_SIM_TICKS: usize = counter::COUNT + 9;
/// the volume ledger (design section 41), microlitres: emitted so far (what the emitters asked for), now in particles, now
/// in films, now soaked up by materials, now dry residue, evaporated so far, lost so far (died, not emitted for want of
/// room, films gone with the atlas cleared or packed again). Emitted = the rest, up to what is in flight in a queue
pub const STAT_VOL_EMITTED: usize = counter::COUNT + 10;
pub const STAT_VOL_PARTICLES: usize = counter::COUNT + 11;
pub const STAT_VOL_FILM: usize = counter::COUNT + 12;
pub const STAT_VOL_SOAKED: usize = counter::COUNT + 13;
pub const STAT_VOL_RESIDUE: usize = counter::COUNT + 14;
pub const STAT_VOL_EVAPORATED: usize = counter::COUNT + 15;
pub const STAT_VOL_LOST: usize = counter::COUNT + 16;
/// the mesh (renderer instance id) of the fastest surface under an attached column (counter::SURFACE_FASTEST its speed)
pub const STAT_SURFACE_MESH: usize = counter::COUNT + 17;
/// and its times (ms): total, frame start, sort, solve, collisions, viscosity, debug, the wetness atlas, the fine layer
/// [9 - 12] the fine layer's sort + walls, solve, collisions, forces + viscosity (summed over its substeps)
pub const MS_COUNT: usize = 13;
pub const MS_FINE: usize = 8;

pub struct Published {
    pub stats: [AtomicI32; STAT_COUNT],
    /// f32 bits
    pub ms: [AtomicU32; MS_COUNT],
    pub system: AtomicBool, // a system exists (RTB_LiquidGetStats returns 0 otherwise)
    pub debug_srv: AtomicPtr<c_void>,
    pub debug_width: AtomicI32,
    pub debug_height: AtomicI32,
    // P1: the wetness atlas for Unity (its D3D11 view, size, encoding, a number that changes with every new packing)
    pub atlas_srv: AtomicPtr<c_void>,
    pub atlas_width: AtomicI32,
    pub atlas_height: AtomicI32,
    pub atlas_encoding: AtomicI32,
    pub atlas_generation: AtomicI32,
    // the liquid of each texel's films (its own D3D11 view; R8G8: the clear film's liquid + 1, the turbid film's, 0 none)
    pub atlas_types_srv: AtomicPtr<c_void>,
    // P2: the liquid's surface for Unity (its two D3D11 views and their size)
    pub surface_a: AtomicPtr<c_void>,
    pub surface_b: AtomicPtr<c_void>,
    pub surface_width: AtomicI32,
    pub surface_height: AtomicI32,
}

pub static PUBLISHED: Published = Published {
    stats: [const { AtomicI32::new(0) }; STAT_COUNT],
    ms: [const { AtomicU32::new(0) }; MS_COUNT],
    system: AtomicBool::new(false),
    debug_srv: AtomicPtr::new(std::ptr::null_mut()),
    debug_width: AtomicI32::new(0),
    debug_height: AtomicI32::new(0),
    atlas_srv: AtomicPtr::new(std::ptr::null_mut()),
    atlas_width: AtomicI32::new(0),
    atlas_height: AtomicI32::new(0),
    atlas_encoding: AtomicI32::new(0),
    atlas_generation: AtomicI32::new(0),
    atlas_types_srv: AtomicPtr::new(std::ptr::null_mut()),
    surface_a: AtomicPtr::new(std::ptr::null_mut()),
    surface_b: AtomicPtr::new(std::ptr::null_mut()),
    surface_width: AtomicI32::new(0),
    surface_height: AtomicI32::new(0),
};

impl Published {
    pub fn stat(&self, i: usize, value: i32) {
        self.stats[i].store(value, Ordering::Relaxed);
    }

    pub fn set_ms(&self, i: usize, value: f64) {
        self.ms[i].store((value as f32).to_bits(), Ordering::Relaxed);
    }

    pub fn get_ms(&self, i: usize) -> f32 {
        f32::from_bits(self.ms[i].load(Ordering::Relaxed))
    }
}

// ---- the bridge's callbacks

pub type LogFn = extern "C" fn(line: *const c_char);
pub type TrackMemoryFn = extern "C" fn(category: i32, delta_bytes: i64);

static LOG: AtomicUsize = AtomicUsize::new(0);
static TRACK: AtomicUsize = AtomicUsize::new(0);

pub fn set_callbacks(log: Option<LogFn>, track: Option<TrackMemoryFn>) {
    LOG.store(log.map_or(0, |f| f as usize), Ordering::Release);
    TRACK.store(track.map_or(0, |f| f as usize), Ordering::Release);
}

/// One line into the bridge's log (nothing when there is no log)
pub fn log(line: &str) {
    let f = LOG.load(Ordering::Acquire);
    if f == 0 {
        return;
    }
    // SAFETY: stored from a LogFn
    let f: LogFn = unsafe { std::mem::transmute::<usize, LogFn>(f) };
    let text = CString::new(line.replace('\0', " ")).unwrap_or_default();
    f(text.as_ptr());
}

/// RTB_TrackMemory: the bridge's memory ledger
pub fn track_memory(category: i32, delta: i64) {
    let f = TRACK.load(Ordering::Acquire);
    if f == 0 {
        return;
    }
    // SAFETY: stored from a TrackMemoryFn
    let f: TrackMemoryFn = unsafe { std::mem::transmute::<usize, TrackMemoryFn>(f) };
    f(category, delta);
}

#[cfg(test)]
mod tests {
    use super::*;

    fn settings_values() -> Vec<f32> {
        vec![1.0, 65536.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 30.0, 200.0, -50.0, 0.05, 0.8, 0.0]
    }

    #[test]
    fn settings_parse_and_clamp() {
        let mut v = settings_values();
        let s = Settings::from_values(&v).unwrap();
        assert_eq!(s, Settings { contact_frames: 15.0, ..Settings::default() }); // contact frames clamp to 15
        v[5] = 1.0; // one iteration is not allowed
        v[3] = 5000.0;
        v[1] = 10.0;
        let s = Settings::from_values(&v).unwrap();
        assert_eq!((s.iterations, s.substep_hz, s.capacity), (2, 960.0, 1024));
        // the optional ones
        v.extend_from_slice(&[2.0, 0.0, 0.0]);
        let s = Settings::from_values(&v).unwrap();
        assert_eq!((s.tier, s.wetness, s.boundary, s.film), (2, false, false, true));
        v.push(0.0);
        assert!(!Settings::from_values(&v).unwrap().film);
        v.pop();
        v[15] = f32::NAN; // not finite: the default
        assert_eq!(Settings::from_values(&v).unwrap().tier, 0);
        // too few, or a required one not finite: nothing
        assert!(Settings::from_values(&v[..14]).is_none());
        v[3] = f32::INFINITY;
        assert!(Settings::from_values(&v).is_none());
    }

    #[test]
    fn commit_parses_emitters_and_boxes() {
        let mut e = vec![0.0f32; 32];
        e[0] = 7.0;
        e[8] = 50.0; // L/s, clamped to 20
        e[16] = 8.0;
        e[16 + 3] = f32::NAN; // left out
        let boxes = [0.0, 0.0, 0.0, 1.0, 1.0, 1.0, 0.0, 0.0, 0.0, f32::INFINITY, 1.0, 1.0];
        let c = Commit::from_values(3, 1.5, &e, &boxes).unwrap();
        assert_eq!(c.emitters.len(), 1);
        assert_eq!(c.emitters[0].id, 7);
        assert!((c.emitters[0].rate - 0.02).abs() < 1e-7);
        assert_eq!(c.boxes.len(), 6);
        assert!(Commit::from_values(-1, 0.0, &[], &[]).is_none());
        assert!(Commit::from_values(0, f64::NAN, &[], &[]).is_none());
    }

    #[test]
    fn meshes_materials_and_requests() {
        let mut s = Shared::default();
        s.set_mesh(5, 1, 3);
        assert_eq!(s.mesh_flags[&5], 1 | (3 << 8) | 0x2000);
        s.set_material(9, 40);
        assert_eq!(s.material_profiles[&9], 40 & 31);
        s.set_material(9, -1);
        assert!(!s.material_profiles.contains_key(&9));
        s.set_wetting(0, &[60.0, 70.0, 1.0, 2.0]);
        assert_eq!(s.wetting[0].receding, 60.0); // never above the advancing angle
        for _ in 0..64 {
            assert_eq!(s.deposit_surface(1, 0.0, 0.0, 1.0, 1.0, 5.0, 0.0), 0);
        }
        assert_eq!(s.deposit_surface(1, 0.0, 0.0, 1.0, 1.0, 5.0, 0.0), -2);
        assert_eq!(s.deposit_surface(0, 0.0, 0.0, 1.0, 1.0, 5.0, 0.0), -1);
    }
}
