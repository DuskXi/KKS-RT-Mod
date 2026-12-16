//! LIQUID_ONLY=scene: the liquid line's offline runs (design section 69). An exported scene (the skin line's
//! liquid_scenes/<pose>, flattened by tools/liquid_offline/prep_scene.py into scene.txt and mesh.bin), a shot at it, the
//! liquid simulated by the engine as the game runs it (the same C ABI, the same liquid and wetting arrays), drawn on the
//! CPU: light rendering, heavy simulation. The scene stands still (the semen alone moves until the static scene is
//! right), so it is rasterised once per view (vertex colours, a key light with its shadow map, a sky); the particles are
//! splatted each drawn frame (free ones as spheres, the attached layer's columns as discs of their height), the liquid's
//! depth smoothed in screen space, shaded as a turbid liquid (its measured reduced scattering, Fresnel, a sharp highlight).
//! Frames go to <view>.rgb (raw 8-bit RGB, 2560 x 1440 at 30 a second of simulated time; this program starts no process:
//! ffmpeg makes the video afterwards, tools/liquid_offline/encode.sh). A run ends when the liquid has settled, or on a
//! non-decaying oscillation, or at the cap, never at a fixed length; run.txt says which and when.
//!   LIQUID_SCENE=<dir: scene.txt, mesh.bin>  LIQUID_SHOT=<n> (a 2 mL test jet, the shot's aim) | spurts:<n> (the real
//!   7-spurt train along the shot's aim)  LIQUID_OUT=<dir>  LIQUID_SCENE_MAX=<s, 60>  LIQUID_SCENE_WIDTH=<2560>
//!   LIQUID_SCENE_SLOW=<s, 1.5: the first seconds also drawn at 240 a second, slow motion>

use crate::common::*;
use crate::view::*;
use kks_liquid::abi::{LqFrame, LqRecordOwner};
use kks_liquid::system::DUMP_FLOATS;
use kks_liquid::*;
use std::io::Write;
use windows::core::Interface;
use windows::Win32::Graphics::Direct3D12::*;

const FLOOR_ID: i32 = 999;

pub struct SceneMesh {
    pub id: i32,
    pub solid: i32,
    pub profile: i32,
    pub class: String,
    pub name: String,
    pub pos: Vec<f32>,
    pub nrm: Vec<f32>,
    pub uv: Vec<f32>,
    pub col: Vec<[u8; 4]>,
    pub idx: Vec<u32>,
}

pub struct Shot {
    pub index: usize,
    pub mode: String,
    pub target: String,
    pub pos: [f32; 3],
    pub dir: [f32; 3],
    pub speed: f32,
    pub target_point: [f32; 3],
    pub target_normal: [f32; 3],
}

pub struct Spurt {
    pub start: f32,
    pub ml: f32,
    pub peak: f32,
    pub seconds: f32,
    pub kind: i32,
}

pub struct Scene {
    pub pose: String,
    pub types: Vec<(usize, String, Vec<f32>)>,
    pub optics: Vec<[f32; 7]>, // absorption (rgb, /mm), reduced scattering (rgb, /mm), index
    pub wetting: Vec<(usize, Vec<f32>)>,
    pub meshes: Vec<SceneMesh>,
    pub floor_y: f32,
    pub floor_profile: i32,
    pub bounds: [f32; 6],
    pub up: [f32; 3],
    pub front: [f32; 3],
    pub key: [f32; 3], // the first directional light's direction (where the light goes)
    pub jet: (f32, f32, f32, i32), // L/s, s, spread (degrees), type
    pub shots: Vec<Shot>,
    pub opening: f32, // m2
    pub spurts: Vec<Spurt>,
}

fn floats(f: &[&str]) -> Vec<f32> {
    f.iter().map(|s| s.parse::<f32>().unwrap()).collect()
}

pub fn load(dir: &std::path::Path) -> Scene {
    let text = std::fs::read_to_string(dir.join("scene.txt")).expect("scene.txt (tools/liquid_offline/prep_scene.py)");
    let bin = std::fs::read(dir.join("mesh.bin")).expect("mesh.bin");
    let mut s = Scene {
        pose: String::new(),
        types: Vec::new(),
        optics: vec![[0.0; 7]; 16],
        wetting: Vec::new(),
        meshes: Vec::new(),
        floor_y: 0.0,
        floor_profile: 0,
        bounds: [0.0; 6],
        up: [0.0, 1.0, 0.0],
        front: [0.0, 0.0, -1.0],
        key: [0.4, -0.34, 0.85],
        jet: (0.004, 0.5, 0.0, 1),
        shots: Vec::new(),
        opening: 8e-6,
        spurts: Vec::new(),
    };
    let mut lights = 0;
    for line in text.lines() {
        let f: Vec<&str> = line.split_whitespace().collect();
        if f.is_empty() {
            continue;
        }
        match f[0] {
            "scene" => s.pose = f[1].to_string(),
            "type" => s.types.push((f[1].parse().unwrap(), f[2].to_string(), floats(&f[3..]))),
            "optics" => {
                let v = floats(&f[2..]);
                s.optics[f[1].parse::<usize>().unwrap()].copy_from_slice(&v[..7]);
            }
            "wetting" => s.wetting.push((f[1].parse().unwrap(), floats(&f[3..]))),
            "mesh" => {
                let (n, t, at) = (f[4].parse::<usize>().unwrap(), f[5].parse::<usize>().unwrap(), f[6].parse::<usize>().unwrap());
                let f32s = |from: usize, count: usize| -> Vec<f32> {
                    bin[from..from + count * 4].chunks_exact(4).map(|c| f32::from_le_bytes([c[0], c[1], c[2], c[3]])).collect()
                };
                let pos = f32s(at, 3 * n);
                let nrm = f32s(at + 12 * n, 3 * n);
                let uv = f32s(at + 24 * n, 2 * n);
                let col: Vec<[u8; 4]> = bin[at + 32 * n..at + 36 * n].chunks_exact(4).map(|c| [c[0], c[1], c[2], c[3]]).collect();
                let idx: Vec<u32> =
                    bin[at + 36 * n..at + 36 * n + 12 * t].chunks_exact(4).map(|c| u32::from_le_bytes([c[0], c[1], c[2], c[3]])).collect();
                s.meshes.push(SceneMesh {
                    id: f[1].parse().unwrap(),
                    solid: f[2].parse().unwrap(),
                    profile: f[3].parse().unwrap(),
                    class: f[7].to_string(),
                    name: f[8].to_string(),
                    pos,
                    nrm,
                    uv,
                    col,
                    idx,
                });
            }
            "floor" => {
                s.floor_y = f[1].parse().unwrap();
                s.floor_profile = f[2].parse().unwrap();
            }
            "bounds" => s.bounds.copy_from_slice(&floats(&f[1..7])),
            "bodyup" => s.up.copy_from_slice(&floats(&f[1..4])),
            "bodyfront" => s.front.copy_from_slice(&floats(&f[1..4])),
            "light" => {
                if f[1] == "Directional" && lights == 0 {
                    let v = floats(&f[2..]);
                    s.key = normalized([v[3], v[4], v[5]]);
                    lights += 1;
                }
            }
            "jet" => {
                let v = floats(&f[1..]);
                s.jet = (v[0], v[1], v[2], v[3] as i32);
            }
            "shot" => {
                let v = floats(&f[4..]);
                s.shots.push(Shot {
                    index: f[1].parse().unwrap(),
                    mode: f[2].to_string(),
                    target: f[3].to_string(),
                    pos: [v[0], v[1], v[2]],
                    dir: normalized([v[3], v[4], v[5]]),
                    speed: v[6],
                    target_point: [v[7], v[8], v[9]],
                    target_normal: normalized([v[10], v[11], v[12]]),
                });
            }
            "opening" => s.opening = f[1].parse::<f32>().unwrap() * 1e-6,
            "spurt" => {
                let v = floats(&f[1..]);
                s.spurts.push(Spurt { start: v[0], ml: v[1], peak: v[2], seconds: v[3], kind: v[4] as i32 });
            }
            _ => {}
        }
    }
    s
}

// ---- the CPU renderer

fn cross(a: [f32; 3], b: [f32; 3]) -> [f32; 3] {
    [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]]
}
fn sub(a: [f32; 3], b: [f32; 3]) -> [f32; 3] {
    [a[0] - b[0], a[1] - b[1], a[2] - b[2]]
}
fn add(a: [f32; 3], b: [f32; 3]) -> [f32; 3] {
    [a[0] + b[0], a[1] + b[1], a[2] + b[2]]
}
fn scale(a: [f32; 3], s: f32) -> [f32; 3] {
    [a[0] * s, a[1] * s, a[2] * s]
}
fn srgb_to_linear(c: u8) -> f32 {
    let c = f32::from(c) / 255.0;
    if c <= 0.04045 {
        c / 12.92
    } else {
        ((c + 0.055) / 1.055).powf(2.4)
    }
}
fn linear_to_srgb(c: f32) -> u8 {
    let c = c.clamp(0.0, 1.0);
    let s = if c <= 0.003_130_8 { c * 12.92 } else { 1.055 * c.powf(1.0 / 2.4) - 0.055 };
    (s * 255.0 + 0.5) as u8
}

/// A pinhole view: world -> camera (x right, y up, looking down -z), pixels top-down
#[derive(Clone, Copy)]
pub struct View {
    pub eye: [f32; 3],
    pub axes: [[f32; 3]; 3], // right, up, back
    pub f: f32,              // 1 / tan(half the vertical field)
    pub width: usize,
    pub height: usize,
}

impl View {
    pub fn look(eye: [f32; 3], target: [f32; 3], up: [f32; 3], fov_degrees: f32, width: usize, height: usize) -> View {
        let z = normalized(sub(eye, target));
        let x = normalized(cross(up, z));
        let y = cross(z, x);
        View { eye, axes: [x, y, z], f: 1.0 / (0.5 * fov_degrees).to_radians().tan(), width, height }
    }
    /// camera space
    pub fn to_cam(&self, p: [f32; 3]) -> [f32; 3] {
        let d = sub(p, self.eye);
        [dot(d, self.axes[0]), dot(d, self.axes[1]), dot(d, self.axes[2])]
    }
    /// pixel coordinates (continuous) and the depth along the view (> 0 in front)
    pub fn project(&self, c: [f32; 3]) -> (f32, f32, f32) {
        let depth = -c[2];
        let aspect = self.width as f32 / self.height as f32;
        let nx = c[0] * self.f / aspect / depth;
        let ny = c[1] * self.f / depth;
        ((nx * 0.5 + 0.5) * self.width as f32, (0.5 - ny * 0.5) * self.height as f32, depth)
    }
    /// the camera-space ray through a pixel position (z -1)
    pub fn ray(&self, x: f32, y: f32) -> [f32; 3] {
        let aspect = self.width as f32 / self.height as f32;
        [((x / self.width as f32) * 2.0 - 1.0) * aspect / self.f, (1.0 - (y / self.height as f32) * 2.0) / self.f, -1.0]
    }
}

/// Rows split over the machine's threads
fn par_rows<T: Send>(rows: &mut [T], width: usize, f: impl Fn(usize, &mut [T]) + Sync) {
    // half the machine by default (LIQUID_SCENE_THREADS): the skin line builds Unity beside it
    let threads = std::env::var("LIQUID_SCENE_THREADS")
        .ok()
        .and_then(|v| v.parse::<usize>().ok())
        .unwrap_or_else(|| std::thread::available_parallelism().map_or(8, |n| n.get()) / 2)
        .clamp(1, 32);
    let height = rows.len() / width;
    let band = height.div_ceil(threads).max(1);
    std::thread::scope(|scope| {
        for (b, chunk) in rows.chunks_mut(band * width).enumerate() {
            let f = &f;
            scope.spawn(move || {
                for (r, row) in chunk.chunks_mut(width).enumerate() {
                    f(b * band + r, row);
                }
            });
        }
    });
}

/// The exposure the frames are shown at (linear radiance times this, then the ACES curve)
const EXPOSURE: f32 = 0.5;
/// The key light's irradiance and the sky's (relative): a strong key, little fill, so that shapes and shadows read
const KEY: f32 = 1.3;

/// How the scene is coloured (LIQUID_SCENE_SHADE): uv (the default: a UV checker, its texture coordinates as false colour
/// with a grid, the floor a 5 cm checker in world space; white liquid stands out on it and bends its lines) or lit (the
/// exported vertex colours)
fn shade_uv() -> bool {
    std::env::var("LIQUID_SCENE_SHADE").map_or(true, |v| v != "lit")
}

/// A UV checker's colour (linear): the coordinates as false colour, 32 x 32 cells, alternate cells darker, grid lines
fn uv_checker(uv: [f32; 2]) -> [f32; 3] {
    let (u, v) = (uv[0] - uv[0].floor(), uv[1] - uv[1].floor());
    let cells = 32.0;
    let (cu, cv) = ((u * cells).floor() as i64, (v * cells).floor() as i64);
    let base = [0.10 + 0.55 * u, 0.10 + 0.55 * v, 0.30 + 0.30 * (1.0 - 0.5 * (u + v))];
    let check = if (cu + cv).rem_euclid(2) == 0 { 1.0 } else { 0.70 };
    let (fu, fv) = ((u * cells).fract(), (v * cells).fract());
    let line = if fu < 0.05 || fv < 0.05 { 0.30 } else { 1.0 };
    base.map(|c| c * check * line)
}

/// The floor's checker: 5 cm squares in world space, grey
fn floor_checker(p: [f32; 3]) -> [f32; 3] {
    let (cx, cz) = ((p[0] / 0.05).floor() as i64, (p[2] / 0.05).floor() as i64);
    let g = if (cx + cz).rem_euclid(2) == 0 { 0.30 } else { 0.16 };
    [g, g, g * 1.05]
}

/// The static scene seen from a view, rasterised at twice its size and filtered down: linear colour per pixel, the light
/// falling on it (for the films), and at each pixel's first sample its depth (infinite: nothing), normal, mesh slot (-1
/// none) and uv (where its films are in the wetness atlas)
pub struct Backdrop {
    pub colour: Vec<[f32; 3]>,
    pub light: Vec<f32>,
    pub depth: Vec<f32>,
    pub normal: Vec<[f32; 3]>,
    pub mesh: Vec<i32>,
    pub uv: Vec<[f32; 2]>,
}

struct Triangle {
    p: [[f32; 3]; 3],
    n: [[f32; 3]; 3],
    c: [[f32; 3]; 3],
    uv: [[f32; 2]; 3],
    mesh: i32,
}

/// The scene's triangles and the floor's (its slot after the meshes', its uv as the GPU's floor mesh has it)
fn scene_triangles(scene: &Scene) -> Vec<Triangle> {
    let mut out = Vec::new();
    for (slot, m) in scene.meshes.iter().enumerate() {
        // skin's reflectance: the card's painted colour (about 0.95 / 0.75 / 0.64) times 0.6, a real light skin's diffuse
        // reflectance (0.55 - 0.65 / 0.40 - 0.50 / 0.30 - 0.40): the skin line's value ([Skin] Skin reflectance
        // scale), on the linear colour
        let reflectance = if m.class == "skin" || m.class == "face" { 0.6 } else { 1.0 };
        for t in m.idx.chunks_exact(3) {
            let v = |i: u32| -> ([f32; 3], [f32; 3], [f32; 3], [f32; 2]) {
                let i = i as usize;
                let c = m.col[i];
                (
                    [m.pos[3 * i], m.pos[3 * i + 1], m.pos[3 * i + 2]],
                    [m.nrm[3 * i], m.nrm[3 * i + 1], m.nrm[3 * i + 2]],
                    [srgb_to_linear(c[0]) * reflectance, srgb_to_linear(c[1]) * reflectance, srgb_to_linear(c[2]) * reflectance],
                    [m.uv[2 * i], m.uv[2 * i + 1]],
                )
            };
            let (a, b, c) = (v(t[0]), v(t[1]), v(t[2]));
            out.push(Triangle { p: [a.0, b.0, c.0], n: [a.1, b.1, c.1], c: [a.2, b.2, c.2], uv: [a.3, b.3, c.3], mesh: slot as i32 });
        }
    }
    // the floor: a 6 m square of a light wood under her
    let (cx, cz, y) = (0.5 * (scene.bounds[0] + scene.bounds[3]), 0.5 * (scene.bounds[2] + scene.bounds[5]), scene.floor_y);
    let wood = [0.42, 0.30, 0.19];
    let q = [[cx - 3.0, y, cz - 3.0], [cx + 3.0, y, cz - 3.0], [cx + 3.0, y, cz + 3.0], [cx - 3.0, y, cz + 3.0]];
    let quv = [[0.0, 0.0], [1.0, 0.0], [1.0, 1.0], [0.0, 1.0]];
    let up = [0.0, 1.0, 0.0];
    let slot = scene.meshes.len() as i32;
    out.push(Triangle { p: [q[0], q[2], q[1]], n: [up; 3], c: [wood; 3], uv: [quv[0], quv[2], quv[1]], mesh: slot });
    out.push(Triangle { p: [q[0], q[3], q[2]], n: [up; 3], c: [wood; 3], uv: [quv[0], quv[3], quv[2]], mesh: slot });
    out
}

/// Depth from the key light (orthographic over the scene's bounds) for the shadows
struct ShadowMap {
    axes: [[f32; 3]; 3],
    origin: [f32; 3],
    size: f32,
    res: usize,
    depth: Vec<f32>,
}

impl ShadowMap {
    fn new(tris: &[Triangle], key: [f32; 3], bounds: [f32; 6]) -> ShadowMap {
        let z = scale(key, -1.0); // towards the light
        let helper = if z[1].abs() < 0.9 { [0.0, 1.0, 0.0] } else { [1.0, 0.0, 0.0] };
        let x = normalized(cross(helper, z));
        let y = cross(z, x);
        let centre = [0.5 * (bounds[0] + bounds[3]), 0.5 * (bounds[1] + bounds[4]), 0.5 * (bounds[2] + bounds[5])];
        let size = ((bounds[3] - bounds[0]).max(bounds[4] - bounds[1]).max(bounds[5] - bounds[2])) * 0.75 + 0.2;
        let res = 4096;
        let mut depth = vec![f32::INFINITY; res * res];
        let origin = add(centre, scale(z, 10.0));
        for t in tris {
            let s = t.p.map(|p| {
                let d = sub(p, origin);
                [(dot(d, x) / size * 0.5 + 0.5) * res as f32, (0.5 - dot(d, y) / size * 0.5) * res as f32, -dot(d, z)]
            });
            raster(&s, res, res, |px, py, w| {
                let d = w[0] * s[0][2] + w[1] * s[1][2] + w[2] * s[2][2];
                let at = py * res + px;
                if d < depth[at] {
                    depth[at] = d;
                }
            });
        }
        ShadowMap { axes: [x, y, z], origin, size, res, depth }
    }
    /// how lit a point is (0 - 1), 3 x 3 percentage-closer
    fn lit(&self, p: [f32; 3]) -> f32 {
        let d = sub(p, self.origin);
        let u = (dot(d, self.axes[0]) / self.size * 0.5 + 0.5) * self.res as f32;
        let v = (0.5 - dot(d, self.axes[1]) / self.size * 0.5) * self.res as f32;
        let z = -dot(d, self.axes[2]);
        let mut sum = 0.0;
        for dy in -1..=1 {
            for dx in -1..=1 {
                let (x, y) = (u as i64 + dx, v as i64 + dy);
                if x < 0 || y < 0 || x >= self.res as i64 || y >= self.res as i64 {
                    sum += 1.0;
                    continue;
                }
                sum += if z <= self.depth[y as usize * self.res + x as usize] + 0.004 { 1.0 } else { 0.0 };
            }
        }
        sum / 9.0
    }
}

/// Covers a screen-space triangle (x, y, depth per corner), calling back per pixel with its barycentrics (screen-space;
/// the caller corrects for perspective where it matters)
fn raster(s: &[[f32; 3]; 3], width: usize, height: usize, mut f: impl FnMut(usize, usize, [f32; 3])) {
    let min_x = s.iter().map(|v| v[0]).fold(f32::INFINITY, f32::min).floor().max(0.0) as i64;
    let max_x = s.iter().map(|v| v[0]).fold(f32::NEG_INFINITY, f32::max).ceil().min(width as f32 - 1.0) as i64;
    let min_y = s.iter().map(|v| v[1]).fold(f32::INFINITY, f32::min).floor().max(0.0) as i64;
    let max_y = s.iter().map(|v| v[1]).fold(f32::NEG_INFINITY, f32::max).ceil().min(height as f32 - 1.0) as i64;
    if min_x > max_x || min_y > max_y {
        return;
    }
    let area = (s[1][0] - s[0][0]) * (s[2][1] - s[0][1]) - (s[2][0] - s[0][0]) * (s[1][1] - s[0][1]);
    if area.abs() < 1e-12 {
        return;
    }
    for y in min_y..=max_y {
        for x in min_x..=max_x {
            let (px, py) = (x as f32 + 0.5, y as f32 + 0.5);
            let w0 = ((s[1][0] - px) * (s[2][1] - py) - (s[2][0] - px) * (s[1][1] - py)) / area;
            let w1 = ((s[2][0] - px) * (s[0][1] - py) - (s[0][0] - px) * (s[2][1] - py)) / area;
            let w2 = 1.0 - w0 - w1;
            if w0 >= 0.0 && w1 >= 0.0 && w2 >= 0.0 {
                f(x as usize, y as usize, [w0, w1, w2]);
            }
        }
    }
}

/// The sky: a soft studio gradient (linear), what a reflection off the liquid shows
fn sky(d: [f32; 3]) -> [f32; 3] {
    let t = (d[1] * 0.5 + 0.5).clamp(0.0, 1.0);
    let top = [1.6, 1.62, 1.68];
    let bottom = [0.10, 0.09, 0.085];
    [bottom[0] + (top[0] - bottom[0]) * t, bottom[1] + (top[1] - bottom[1]) * t, bottom[2] + (top[2] - bottom[2]) * t]
}

/// The light a surface of normal n at p gets: the key light (shadowed) and the sky's ambient
fn irradiance(n: [f32; 3], lit: f32, to_light: [f32; 3]) -> f32 {
    dot(n, to_light).max(0.0) * lit * KEY + 0.07 + 0.08 * n[1].max(0.0)
}

/// a view's world direction from its camera-space one
fn world_dir(view: &View, c: [f32; 3]) -> [f32; 3] {
    add(add(scale(view.axes[0], c[0]), scale(view.axes[1], c[1])), scale(view.axes[2], c[2]))
}

impl Backdrop {
    fn new(tris: &[Triangle], view: &View, shadows: &ShadowMap, key: [f32; 3], uv_mode: bool) -> Backdrop {
        let ss = 2;
        let big = View { width: view.width * ss, height: view.height * ss, ..*view };
        let (w, h) = (big.width, big.height);
        let mut depth = vec![f32::INFINITY; w * h];
        let mut normal = vec![[0.0f32; 3]; w * h];
        let mut albedo = vec![[0.0f32; 3]; w * h];
        let mut mesh = vec![-1i32; w * h];
        let mut uv = vec![[0.0f32; 2]; w * h];
        for t in tris {
            let c = t.p.map(|p| big.to_cam(p));
            if c.iter().any(|v| -v[2] < 0.01) {
                continue; // behind the eye or at it (the views keep their distance)
            }
            let s = c.map(|v| {
                let (x, y, d) = big.project(v);
                [x, y, d]
            });
            raster(&s, w, h, |x, y, b| {
                // perspective-correct barycentrics
                let inv = [b[0] / s[0][2], b[1] / s[1][2], b[2] / s[2][2]];
                let sum = inv[0] + inv[1] + inv[2];
                let p = inv.map(|v| v / sum);
                let d = 1.0 / sum;
                let at = y * w + x;
                if d < depth[at] {
                    depth[at] = d;
                    normal[at] = normalized([0, 1, 2].map(|k| p[0] * t.n[0][k] + p[1] * t.n[1][k] + p[2] * t.n[2][k]));
                    albedo[at] = [0, 1, 2].map(|k| p[0] * t.c[0][k] + p[1] * t.c[1][k] + p[2] * t.c[2][k]);
                    uv[at] = [0, 1].map(|k| p[0] * t.uv[0][k] + p[1] * t.uv[1][k] + p[2] * t.uv[2][k]);
                    mesh[at] = t.mesh;
                }
            });
        }
        let to_light = scale(key, -1.0);
        let floor_slot = tris.last().map_or(-1, |t| t.mesh);
        let mut shaded = vec![[0.0f32; 4]; w * h]; // colour, the light
        par_rows(&mut shaded, w, |y, row| {
            for (x, out) in row.iter_mut().enumerate() {
                let at = y * w + x;
                let r = normalized(world_dir(&big, big.ray(x as f32 + 0.5, y as f32 + 0.5)));
                if depth[at].is_infinite() {
                    let s = scale(sky(r), 0.25);
                    *out = [s[0], s[1], s[2], 0.0];
                    continue;
                }
                let mut n = normal[at];
                // the point: along the ray by the depth (the ray's camera-space z is -1)
                let p = add(big.eye, scale(world_dir(&big, big.ray(x as f32 + 0.5, y as f32 + 0.5)), depth[at]));
                if dot(n, r) > 0.0 {
                    n = scale(n, -1.0); // two-sided (hair cards, thin parts)
                }
                let e = irradiance(n, shadows.lit(add(p, scale(n, 0.002))), to_light);
                let a = if !uv_mode {
                    albedo[at]
                } else if mesh[at] == floor_slot {
                    floor_checker(p)
                } else {
                    uv_checker(uv[at])
                };
                *out = [a[0] * e, a[1] * e, a[2] * e, e];
            }
        });
        // down to the view's size: the colour averaged, the rest the block's first sample
        let (vw, vh) = (view.width, view.height);
        let mut back = Backdrop {
            colour: vec![[0.0; 3]; vw * vh],
            light: vec![0.0; vw * vh],
            depth: vec![f32::INFINITY; vw * vh],
            normal: vec![[0.0; 3]; vw * vh],
            mesh: vec![-1; vw * vh],
            uv: vec![[0.0; 2]; vw * vh],
        };
        for y in 0..vh {
            for x in 0..vw {
                let o = y * vw + x;
                let mut sum = [0.0f32; 4];
                for (dx, dy) in [(0, 0), (1, 0), (0, 1), (1, 1)] {
                    let s = shaded[(ss * y + dy) * w + ss * x + dx];
                    for k in 0..4 {
                        sum[k] += 0.25 * s[k];
                    }
                }
                back.colour[o] = [sum[0], sum[1], sum[2]];
                back.light[o] = sum[3];
                let first = ss * y * w + ss * x;
                // the depth a little behind (a smaller one in front would hide the liquid touching the surface): the
                // block's nearest
                let near = [(0, 0), (1, 0), (0, 1), (1, 1)].iter().map(|(dx, dy)| depth[(ss * y + dy) * w + ss * x + dx]).fold(f32::INFINITY, f32::min);
                back.depth[o] = near;
                back.normal[o] = normal[first];
                back.mesh[o] = mesh[first];
                back.uv[o] = uv[first];
            }
        }
        back
    }
}

/// The films on each view's pixels (clear, turbid; um) from the wetness atlas as Unity sees it: where each mesh's
/// rectangle is (rects: by mesh slot), the pixel's uv in it
fn films_for(warp: &Warp, backs: &[Backdrop], rects: &[Option<(u32, u32, u32, u32)>]) -> Vec<Vec<[f32; 2]>> {
    unsafe {
        let (mut w, mut h, mut encoding, mut generation) = (0, 0, 0, 0);
        let view = kks_liquid::lq_get_atlas(&mut w, &mut h, &mut encoding, &mut generation);
        if view.is_null() {
            return backs.iter().map(|b| vec![[0.0; 2]; b.mesh.len()]).collect();
        }
        let view = windows::Win32::Graphics::Direct3D11::ID3D11ShaderResourceView::from_raw_borrowed(&view).unwrap();
        let texture: windows::Win32::Graphics::Direct3D11::ID3D11Texture2D = view.GetResource().unwrap().cast().unwrap();
        let mut desc = windows::Win32::Graphics::Direct3D11::D3D11_TEXTURE2D_DESC::default();
        texture.GetDesc(&mut desc);
        desc.Usage = windows::Win32::Graphics::Direct3D11::D3D11_USAGE_STAGING;
        desc.BindFlags = 0;
        desc.MiscFlags = 0;
        desc.CPUAccessFlags = windows::Win32::Graphics::Direct3D11::D3D11_CPU_ACCESS_READ.0 as u32;
        let mut staging = None;
        warp.dev11.CreateTexture2D(&desc, None, Some(&mut staging)).unwrap();
        let staging: windows::Win32::Graphics::Direct3D11::ID3D11Texture2D = staging.unwrap();
        warp.context11.CopyResource(&staging, &texture);
        let mut mapped = windows::Win32::Graphics::Direct3D11::D3D11_MAPPED_SUBRESOURCE::default();
        warp.context11.Map(&staging, 0, windows::Win32::Graphics::Direct3D11::D3D11_MAP_READ, 0, Some(&mut mapped)).unwrap();
        let base = mapped.pData.cast::<u8>() as usize;
        let pitch = mapped.RowPitch as usize;
        let (aw, ah) = (desc.Width, desc.Height);
        let texel = |x: u32, y: u32| -> [f32; 2] {
            let row = (base + y as usize * pitch) as *const u8;
            if encoding == 1 {
                let c = |i: usize| f32::from(*row.add(x as usize * 4 + i)) / 255.0;
                [(c(0) * 10.0).exp2() - 1.0, (c(1) * 10.0).exp2() - 1.0]
            } else {
                let half = |i: usize| f16_to_f32(std::ptr::read_unaligned(row.add(x as usize * 8 + i * 2).cast::<u16>()));
                [half(0), half(1)]
            }
        };
        let out = backs
            .iter()
            .map(|b| {
                b.mesh
                    .iter()
                    .zip(&b.uv)
                    .map(|(&m, uv)| {
                        if m < 0 {
                            return [0.0; 2];
                        }
                        let Some((x0, y0, rw, rh)) = rects.get(m as usize).copied().flatten() else {
                            return [0.0; 2];
                        };
                        let u = uv[0] - uv[0].floor();
                        let v = uv[1] - uv[1].floor();
                        // bilinear over the rectangle's texels (the films' texels are about a millimetre: blocks up close)
                        let fx = (x0 as f32 + u * rw as f32 - 0.5).clamp(x0 as f32, (x0 + rw).saturating_sub(1) as f32);
                        let fy = (y0 as f32 + v * rh as f32 - 0.5).clamp(y0 as f32, (y0 + rh).saturating_sub(1) as f32);
                        let (ix, iy) = (fx.floor() as u32, fy.floor() as u32);
                        let (ax, ay) = (fx - ix as f32, fy - iy as f32);
                        let (jx, jy) = ((ix + 1).min(aw - 1), (iy + 1).min(ah - 1));
                        let (a, b, c, d) = (texel(ix.min(aw - 1), iy.min(ah - 1)), texel(jx, iy.min(ah - 1)), texel(ix.min(aw - 1), jy), texel(jx, jy));
                        let mix = |k: usize| (a[k] * (1.0 - ax) + b[k] * ax) * (1.0 - ay) + (c[k] * (1.0 - ax) + d[k] * ax) * ay;
                        [mix(0).max(0.0), mix(1).max(0.0)]
                    })
                    .collect()
            })
            .collect();
        warp.context11.Unmap(&staging, 0);
        out
    }
}

/// A drop's kernel reaches this many times its half lengths: w(s) = (1 - s^2)^3 is a half at s = 0.454, so a lone drop's
/// surface is the drop
const KERNEL_REACH: f32 = 2.2;

/// One particle as the renderer sees it: an ellipsoid (its three axes, unit and orthogonal, and their half lengths)
#[derive(Clone, Copy)]
pub struct Drop {
    pub centre: [f32; 3],
    pub axes: [[f32; 3]; 3],
    pub radii: [f32; 3],
    pub kind: usize,
    pub reach: f32, // its kernel's support over its half lengths (KERNEL_REACH: a lone drop's own surface)
    pub amp: f32,   // its kernel's height: (KERNEL_REACH / reach)^3, its liquid's share whatever its width
}

/// A column of the attached layer as the renderer sees it: where it stands on the surface, the surface's normal there,
/// its volume and its smoothing length (the engine's: 1.6 sqrt(V / H) within [h, 2 h])
#[derive(Clone, Copy)]
pub struct Column {
    pub x: [f32; 3],
    pub n: [f32; 3],
    pub v: f32,
    pub h: f32,      // the reach the surface is reconstructed over (2.5 x the column's spacing)
    pub height: f32, // the engine's H at the column (LiquidDensity)
    pub kind: usize,
}

/// ACES (Narkowicz' fit), then sRGB
fn tone(c: f32) -> u8 {
    let x = c * EXPOSURE;
    linear_to_srgb((x * (2.51 * x + 0.03)) / (x * (2.43 * x + 0.59) + 0.14))
}

/// Liquid and films over the backdrop: the particles' front depth and thickness, the depth smoothed, the normals from
/// it, shaded as a turbid liquid; the films as a thin turbid layer with a wet sheen
/// normals: the liquid drawn as its surface normal in false colour (world xyz as rgb, a little shaded) and the films as a
/// magenta wash by their thickness, its true outline and relief at a glance (for the UV views)
#[allow(clippy::too_many_arguments)]
pub fn draw(view: &View, back: &Backdrop, drops: &[Drop], columns: &[Column], films: &[[f32; 2]], optics: &[[f32; 7]], key: [f32; 3], normals: bool) -> Vec<u8> {
    let (w, h) = (view.width, view.height);
    let mut front = vec![f32::INFINITY; w * h];
    let mut thick = vec![0.0f32; w * h];
    let mut kind = vec![0u8; w * h];
    // LIQUID_SCENE_SURFACE=splat: the drops' union, its depth smoothed on screen (as before); otherwise (field) the surface
    // of their kernels' sum, found along each ray
    let field = std::env::var("LIQUID_SCENE_SURFACE").ok().is_none_or(|v| v != "splat");
    let mut reach_front = vec![f32::INFINITY; w * h];
    let mut reach_back = vec![0.0f32; w * h];
    for d in drops {
        let c = view.to_cam(d.centre);
        let depth = -c[2];
        if depth < 0.02 {
            continue;
        }
        let (sx, sy, _) = view.project(c);
        let largest = d.radii[0].max(d.radii[1]).max(d.radii[2]) * if field { d.reach } else { 1.0 };
        let pixels = largest * view.f * h as f32 * 0.5 / depth;
        let reach = pixels.ceil() as i64 + 1;
        // the ellipsoid's axes in camera space, each divided by its half length: in those coordinates it is the unit sphere
        let a: [[f32; 3]; 3] = std::array::from_fn(|k| {
            let e = d.axes[k];
            scale([dot(e, view.axes[0]), dot(e, view.axes[1]), dot(e, view.axes[2])], 1.0 / d.radii[k].max(1e-7))
        });
        let o = scale(c, -1.0); // the eye relative to the centre, camera space
        let os = [dot(o, a[0]), dot(o, a[1]), dot(o, a[2])];
        let qc = dot(os, os) - 1.0;
        for py in (sy as i64 - reach).max(0)..(sy as i64 + reach + 1).min(h as i64) {
            for px in (sx as i64 - reach).max(0)..(sx as i64 + reach + 1).min(w as i64) {
                let r = view.ray(px as f32 + 0.5, py as f32 + 0.5);
                let rs = [dot(r, a[0]), dot(r, a[1]), dot(r, a[2])];
                let qa = dot(rs, rs);
                let qb = 2.0 * dot(os, rs);
                if field {
                    // the kernel's support: the drop `reach` times as large
                    let k2 = 1.0 / (d.reach * d.reach);
                    let (qa2, qb2, qc2) = (qa * k2, qb * k2, dot(os, os) * k2 - 1.0);
                    let disc2 = qb2 * qb2 - 4.0 * qa2 * qc2;
                    if disc2 > 0.0 {
                        let root = disc2.sqrt();
                        let at = py as usize * w + px as usize;
                        reach_front[at] = reach_front[at].min(((-qb2 - root) / (2.0 * qa2)).max(0.0));
                        reach_back[at] = reach_back[at].max((-qb2 + root) / (2.0 * qa2));
                    }
                }
                let disc = qb * qb - 4.0 * qa * qc;
                if disc <= 0.0 {
                    continue;
                }
                let root = disc.sqrt();
                let t0 = (-qb - root) / (2.0 * qa);
                let t1 = (-qb + root) / (2.0 * qa);
                let at = py as usize * w + px as usize;
                if t0 > 0.0 && t0 < front[at] {
                    front[at] = t0;
                    kind[at] = d.kind as u8;
                }
                thick[at] += (t1 - t0.max(0.0)).max(0.0) * dot(r, r).sqrt();
            }
        }
    }
    // the ray's parameter is along a camera ray of z -1: its length per unit is |r|; front[] in those units, depth too
    for at in 0..w * h {
        if front[at] > back.depth[at] + 0.002 {
            front[at] = f32::INFINITY;
            thick[at] = 0.0;
        }
    }
    // the field: each drop a kernel w(s) = (1 - s^2)^3 over its ellipsoid KERNEL_REACH times as large (s = 1 at its edge), so a
    // lone drop's surface (w = 1/2) is the drop itself; the liquid where their sum is over a half. A hash of the kernels by
    // the cells their supports reach; each ray marched through its kernels' span in quarter-millimetre steps, the crossing
    // bisected, the normal the sum's gradient (the liquid's own smooth surface: no beads, no screen-space smoothing)
    let mut fnormal: Vec<Option<[f32; 3]>> = vec![None; w * h];
    if field {
        struct Kernel {
            c: [f32; 3],
            e: [[f32; 3]; 3],
            inv: [f32; 3], // 1 / its support's half lengths
            amp: f32,
            kind: u8,
        }
        let kernels: Vec<Kernel> = drops
            .iter()
            .map(|d| Kernel { c: d.centre, e: d.axes, inv: d.radii.map(|r| 1.0 / (r * d.reach).max(1e-7)), amp: d.amp, kind: d.kind as u8 })
            .collect();
        let cell = drops.iter().map(|d| d.radii[0].max(d.radii[1]).max(d.radii[2]) * d.reach).fold(0.0005f32, f32::max).min(0.004);
        let cell_of = |p: [f32; 3]| -> (i32, i32, i32) { ((p[0] / cell).floor() as i32, (p[1] / cell).floor() as i32, (p[2] / cell).floor() as i32) };
        let mut grid: std::collections::HashMap<(i32, i32, i32), Vec<u32>> = std::collections::HashMap::new();
        for (k, d) in drops.iter().enumerate() {
            let half: [f32; 3] = std::array::from_fn(|a| (0..3).map(|j| (d.axes[j][a] * d.radii[j] * d.reach).abs()).sum::<f32>());
            let lo = cell_of(sub(d.centre, half));
            let hi = cell_of(add(d.centre, half));
            for gx in lo.0..=hi.0 {
                for gy in lo.1..=hi.1 {
                    for gz in lo.2..=hi.2 {
                        grid.entry((gx, gy, gz)).or_default().push(k as u32);
                    }
                }
            }
        }
        // the sum at p, its gradient, the kind of the kernel weighing most there
        let sample = |p: [f32; 3], with_gradient: bool| -> (f32, [f32; 3], u8) {
            let (mut sum, mut grad, mut best, mut best_w) = (0.0f32, [0.0f32; 3], 0u8, 0.0f32);
            if let Some(list) = grid.get(&cell_of(p)) {
                for &k in list {
                    let kn = &kernels[k as usize];
                    let d = sub(p, kn.c);
                    let u = [dot(kn.e[0], d) * kn.inv[0], dot(kn.e[1], d) * kn.inv[1], dot(kn.e[2], d) * kn.inv[2]];
                    let s2 = dot(u, u);
                    if s2 >= 1.0 {
                        continue;
                    }
                    let one = 1.0 - s2;
                    let wk = kn.amp * one * one * one;
                    sum += wk;
                    if wk > best_w {
                        best_w = wk;
                        best = kn.kind;
                    }
                    if with_gradient {
                        // d w / d p = -6 (1 - s^2)^2 sum_k e_k u_k / R_k
                        let f = -6.0 * kn.amp * one * one;
                        for ((e, ua), inv) in kn.e.iter().zip(u).zip(kn.inv) {
                            grad = add(grad, scale(*e, f * ua * inv));
                        }
                    }
                }
            }
            (sum, grad, best)
        };
        let iso = env_f("LIQUID_SCENE_ISO", 0.5);
        let mut hit = vec![f32::INFINITY; w * h];
        let mut hit_kind = vec![0u8; w * h];
        // a ray's surface: its parameter, the normal there, the liquid
        type RayHit = (f32, Option<[f32; 3]>, u8);
        let results: Vec<Vec<RayHit>> = {
            let mut out: Vec<Vec<RayHit>> = vec![Vec::new(); h];
            par_rows(&mut out, 1, |y, row| {
                let mut line = Vec::with_capacity(w);
                for x in 0..w {
                    let at = y * w + x;
                    let (t0, t1) = (reach_front[at], reach_back[at].min(back.depth[at] + 0.002));
                    if t0.is_nan() || t1.is_nan() || t0 >= t1 {
                        line.push((f32::INFINITY, None, 0u8));
                        continue;
                    }
                    let r = view.ray(x as f32 + 0.5, y as f32 + 0.5);
                    let rw = world_dir(view, r);
                    let len = dot(r, r).sqrt();
                    let step = 0.00025 / len;
                    let point = |t: f32| add(view.eye, scale(rw, t));
                    let (mut t, mut found) = (t0, None);
                    let mut prev = (t0, sample(point(t0), false).0);
                    let mut guard = 0;
                    while t < t1 && guard < 400 {
                        t = (t + step).min(t1);
                        guard += 1;
                        let v = sample(point(t), false).0;
                        if v >= iso {
                            // the crossing between the last step and this one, bisected
                            let (mut a, mut b) = (prev.0, t);
                            for _ in 0..6 {
                                let m = 0.5 * (a + b);
                                if sample(point(m), false).0 >= iso {
                                    b = m;
                                } else {
                                    a = m;
                                }
                            }
                            found = Some(b);
                            break;
                        }
                        prev = (t, v);
                    }
                    match found {
                        Some(tb) => {
                            let (_, g, kd) = sample(point(tb), true);
                            let gl = dot(g, g).sqrt();
                            let nw = if gl > 1e-9 { scale(g, -1.0 / gl) } else { scale(normalized(rw), -1.0) };
                            line.push((tb, Some(nw), kd));
                        }
                        None => line.push((f32::INFINITY, None, 0u8)),
                    }
                }
                row[0] = line;
            });
            out
        };
        for (y, line) in results.into_iter().enumerate() {
            for (x, (t, n, kd)) in line.into_iter().enumerate() {
                let at = y * w + x;
                hit[at] = t;
                hit_kind[at] = kd;
                fnormal[at] = n;
            }
        }
        for at in 0..w * h {
            if hit[at].is_finite() {
                // the turbid layer's thickness: the drops' chords where there were any, else a lone thread's (two of its
                // half widths: a millimetre)
                if thick[at] <= 0.0 {
                    thick[at] = 0.001;
                }
                kind[at] = hit_kind[at];
            } else {
                thick[at] = 0.0;
            }
        }
        front = hit;
    }
    // screen-space smoothing of the depth (bilateral, separable): the particles' bumps become one surface
    let blur = env_f("LIQUID_SCENE_BLUR", if field { 0.0 } else { 1.0 });
    let radius = ((0.0015 * blur * view.f * h as f32 * 0.5 / 0.3).ceil() as i64).clamp(2, ((14.0 * blur).ceil() as i64).max(2)); // LIQUID_SCENE_BLUR spacings at 30 cm
    let smooth = |src: &Vec<f32>, dx: i64, dy: i64| -> Vec<f32> {
        let mut out = vec![f32::INFINITY; w * h];
        par_rows(&mut out, w, |y, row| {
            for (x, o) in row.iter_mut().enumerate() {
                let c = src[y * w + x];
                if c.is_infinite() {
                    continue;
                }
                let (mut sum, mut weight) = (0.0f32, 0.0f32);
                for k in -radius..=radius {
                    let (xx, yy) = (x as i64 + k * dx, y as i64 + k * dy);
                    if xx < 0 || yy < 0 || xx >= w as i64 || yy >= h as i64 {
                        continue;
                    }
                    let v = src[yy as usize * w + xx as usize];
                    if v.is_infinite() || (v - c).abs() > 0.004 {
                        continue;
                    }
                    let s = (k * k) as f32 / (radius * radius) as f32;
                    let g = (-2.0 * s).exp();
                    sum += v * g;
                    weight += g;
                }
                *o = sum / weight.max(1e-9);
            }
        });
        out
    };
    let smoothed = if field { front.clone() } else { smooth(&smooth(&front, 1, 0), 0, 1) };
    // the attached layer as the engine has it (design section 18): its height H(P) = sum V_k W(r, h_k) over the columns,
    // W the 2D Wendland kernel of LayerWh, r along the surface; drawn as the surface raised by H, its normal from that
    let wpos = |xx: usize, yy: usize| -> Option<[f32; 3]> {
        let d = back.depth[yy * w + xx];
        if d.is_infinite() {
            return None;
        }
        Some(add(view.eye, scale(world_dir(view, view.ray(xx as f32 + 0.5, yy as f32 + 0.5)), d)))
    };
    // the surface between the columns: the engine's heights H_k interpolated (Shepard, weights W(r, h) over 2.5 spacings),
    // where the columns' footprints (A_k = V_k / H_k) cover at least half the surface round it: a smooth reconstruction of
    // the layer the engine has (summing V_k W with the engine's own short smoothing lengths drew a bump per column)
    let mut lay = vec![0.0f32; w * h];
    let mut lay_w = vec![0.0f32; w * h];
    let mut lay_cover = vec![0.0f32; w * h];
    let mut lay_kind = vec![0u8; w * h];
    for c in columns {
        let cc = view.to_cam(c.x);
        let depth = -cc[2];
        if depth < 0.02 {
            continue;
        }
        let (sx, sy, _) = view.project(cc);
        let reach = (c.h * view.f * h as f32 * 0.5 / depth).ceil() as i64 + 2;
        for py in (sy as i64 - reach).max(0)..(sy as i64 + reach + 1).min(h as i64) {
            for px in (sx as i64 - reach).max(0)..(sx as i64 + reach + 1).min(w as i64) {
                let at = py as usize * w + px as usize;
                if back.mesh[at] < 0 {
                    continue;
                }
                let Some(p) = wpos(px as usize, py as usize) else { continue };
                let d = sub(p, c.x);
                let dn = dot(d, c.n);
                if dn.abs() > 0.004 {
                    continue; // another surface (the other side of a crease, a limb behind)
                }
                let t = sub(d, scale(c.n, dn));
                let r = dot(t, t).sqrt();
                if r >= c.h {
                    continue;
                }
                let q = r / c.h;
                let a = 1.0 - q;
                let wk = 7.0 / (std::f32::consts::PI * c.h * c.h) * a * a * a * a * (1.0 + 4.0 * q);
                lay[at] += wk * c.height;
                lay_w[at] += wk;
                lay_cover[at] += wk * c.v / c.height.max(1e-6);
                lay_kind[at] = c.kind as u8;
            }
        }
    }
    for at in 0..w * h {
        lay[at] = if lay_cover[at] >= 0.5 && lay_w[at] > 0.0 { lay[at] / lay_w[at] } else { 0.0 };
    }
    let lay_min = 3e-5; // thinner is the films' (the atlas)
    let lay_point = |xx: usize, yy: usize| -> Option<[f32; 3]> {
        let p = wpos(xx, yy)?;
        let at = yy * w + xx;
        let height = if lay[at] > lay_min { lay[at].min(0.02) } else { 0.0 };
        let n = back.normal[at];
        let n = if dot(n, sub(view.eye, p)) < 0.0 { scale(n, -1.0) } else { n };
        Some(add(p, scale(n, height)))
    };
    let to_light = scale(key, -1.0);
    let semen = optics[1];
    let mut pixels = vec![[0u8; 3]; w * h];
    par_rows(&mut pixels, w, |y, row| {
        for (x, out) in row.iter_mut().enumerate() {
            let at = y * w + x;
            let ray = normalized(world_dir(view, view.ray(x as f32 + 0.5, y as f32 + 0.5)));
            let vw = scale(ray, -1.0);
            let mut bg = back.colour[at];
            // the films: a thin turbid layer (its reflectance sigma_s' t / (1 + sigma_s' t), lit as the surface is) and,
            // from a few micrometres, the smooth liquid's sheen (Fresnel off the sky, the key light's highlight)
            let f = films[at];
            let film_um = f[0] + f[1];
            if normals && film_um > 0.05 && back.mesh[at] >= 0 {
                // magenta, full at 50 um and more
                let a = (film_um / 50.0).min(1.0) * 0.85;
                let m = [1.4, 0.05, 1.2];
                for c in 0..3 {
                    bg[c] = bg[c] * (1.0 - a) + m[c] * a;
                }
            } else if film_um > 0.05 && back.mesh[at] >= 0 {
                let mm = f[1] * 1e-3;
                let n = back.normal[at];
                let n = if dot(n, vw) < 0.0 { scale(n, -1.0) } else { n };
                let refl = [0, 1, 2].map(|c| semen[3 + c] * mm / (1.0 + semen[3 + c] * mm));
                let wet = (film_um / 5.0).min(1.0);
                let cos = dot(n, vw).clamp(0.0, 1.0);
                let fresnel = 0.02 + 0.98 * (1.0 - cos).powi(5);
                let r = sub(scale(n, 2.0 * dot(n, vw)), vw);
                let env = sky(r);
                let half = normalized(add(to_light, vw));
                let spec = dot(n, half).max(0.0).powf(300.0) * 8.0 * KEY;
                for c in 0..3 {
                    // a wet surface is a little darker (its own light scattered back through the water: about 0.85)
                    let under = bg[c] * (1.0 - 0.15 * wet);
                    bg[c] = under * (1.0 - refl[c]) + refl[c] * back.light[at] + wet * (fresnel * env[c] * 0.6 + spec);
                }
            }
            let t = smoothed[at];
            let on_layer = lay[at] > lay_min && back.mesh[at] >= 0;
            let layer_depth = if on_layer {
                lay_point(x, y).map_or(f32::INFINITY, |q| -dot(sub(q, view.eye), view.axes[2]))
            } else {
                f32::INFINITY
            };
            if t.is_infinite() && !on_layer {
                *out = [tone(bg[0]), tone(bg[1]), tone(bg[2])];
                continue;
            }
            // the layer's surface in front: its normal from the raised surface's neighbours, its thickness its height
            let (nw, n, mm, liquid) = if layer_depth <= t {
                let q = lay_point(x, y).unwrap();
                let diff = |a: Option<[f32; 3]>, b: Option<[f32; 3]>| -> [f32; 3] {
                    match (a, b) {
                        (Some(a), Some(b)) => scale(sub(a, b), 0.5),
                        (Some(a), None) => sub(a, q),
                        (None, Some(b)) => sub(q, b),
                        (None, None) => [0.0; 3],
                    }
                };
                let dx = diff(if x + 1 < w { lay_point(x + 1, y) } else { None }, if x > 0 { lay_point(x - 1, y) } else { None });
                let dy = diff(if y + 1 < h { lay_point(x, y + 1) } else { None }, if y > 0 { lay_point(x, y - 1) } else { None });
                let mut nw = normalized(cross(dy, dx));
                if dot(nw, vw) < 0.0 {
                    nw = scale(nw, -1.0);
                }
                if !nw[0].is_finite() || dot(nw, nw) < 0.5 {
                    nw = back.normal[at];
                }
                let n = [dot(nw, view.axes[0]), dot(nw, view.axes[1]), dot(nw, view.axes[2])];
                (nw, n, (lay[at] * 1000.0).min(20.0), lay_kind[at] as usize)
            } else {
            // view-space position from the smoothed parameter along the camera ray, the normal from the neighbours'
            let pos = |xx: usize, yy: usize| -> Option<[f32; 3]> {
                let v = smoothed[yy * w + xx];
                if v.is_infinite() {
                    return None;
                }
                Some(scale(view.ray(xx as f32 + 0.5, yy as f32 + 0.5), v))
            };
            let p = pos(x, y).unwrap();
            let pick = |a: Option<[f32; 3]>, b: Option<[f32; 3]>| -> [f32; 3] {
                match (a, b) {
                    (Some(a), Some(b)) => {
                        if (a[2] - p[2]).abs() < (b[2] - p[2]).abs() {
                            sub(a, p)
                        } else {
                            sub(p, b)
                        }
                    }
                    (Some(a), None) => sub(a, p),
                    (None, Some(b)) => sub(p, b),
                    (None, None) => [0.0; 3],
                }
            };
            let ddx = pick(if x + 1 < w { pos(x + 1, y) } else { None }, if x > 0 { pos(x - 1, y) } else { None });
            let ddy = pick(if y + 1 < h { pos(x, y + 1) } else { None }, if y > 0 { pos(x, y - 1) } else { None });
            let mut n = normalized(cross(ddy, ddx)); // camera space, towards the eye
            if let Some(fw) = fnormal[at] {
                n = [dot(fw, view.axes[0]), dot(fw, view.axes[1]), dot(fw, view.axes[2])];
            }
            if n[2] < 0.0 {
                n = scale(n, -1.0);
            }
            if !(n[0].is_finite()) || dot(n, n) < 0.5 {
                n = [0.0, 0.0, 1.0];
            }
            let nw = normalized(world_dir(view, n));
            (nw, n, (thick[at] * 1000.0).min(20.0), kind[at] as usize)
            };
            if normals {
                let shade = 0.55 + 0.45 * dot(nw, to_light).max(0.0);
                *out = [0, 1, 2].map(|c| ((nw[c] * 0.5 + 0.5) * shade * 255.0).clamp(0.0, 255.0) as u8);
                continue;
            }
            let o = optics[liquid];
            // a turbid layer over what is behind it: the reflectance of its scattering, the rest through its absorption
            let refl = [0, 1, 2].map(|c| o[3 + c] * mm / (1.0 + o[3 + c] * mm));
            let trans = [0, 1, 2].map(|c| (1.0 - refl[c]) * (-o[c] * mm).exp());
            // what is behind, bent a little (screen-space refraction)
            let shift = mm * 1.5;
            let bx = (x as f32 - n[0] * shift).clamp(0.0, w as f32 - 1.0) as usize;
            let by = (y as f32 + n[1] * shift).clamp(0.0, h as f32 - 1.0) as usize;
            let behind = back.colour[by * w + bx];
            // a turbid liquid carries light round to its unlit side (its scattering: a wrapped key light, w 0.6) and lets its
            // surroundings' light through (the ambient a little up)
            let wrap = 0.6;
            let lit = ((dot(nw, to_light) + wrap) / (1.0 + wrap)).max(0.0) * KEY + 0.12 + 0.10 * nw[1].max(0.0);
            let cos = dot(nw, vw).clamp(0.0, 1.0);
            let f0 = ((o[6] - 1.0) / (o[6] + 1.0)).powi(2);
            let fresnel = f0 + (1.0 - f0) * (1.0 - cos).powi(5);
            let r = sub(scale(nw, 2.0 * dot(nw, vw)), vw);
            let env = sky(r);
            let half = normalized(add(to_light, vw));
            let spec = (dot(nw, half).max(0.0).powf(500.0) * 10.0 + dot(nw, half).max(0.0).powf(40.0) * 0.15) * KEY;
            let c = [0, 1, 2].map(|c| (refl[c] * lit + trans[c] * behind[c]) * (1.0 - fresnel) + fresnel * env[c] + spec);
            *out = [tone(c[0]), tone(c[1]), tone(c[2])];
        }
    });
    pixels.into_iter().flatten().collect()
}

// ---- the run

fn env_f(name: &str, default: f32) -> f32 {
    std::env::var(name).ok().and_then(|v| v.parse().ok()).unwrap_or(default)
}

pub fn run() {
    // below normal: a long CPU-heavy run must not starve the other lines' builds (the skin line's Unity)
    unsafe {
        let _ = windows::Win32::System::Threading::SetPriorityClass(
            windows::Win32::System::Threading::GetCurrentProcess(),
            windows::Win32::System::Threading::BELOW_NORMAL_PRIORITY_CLASS,
        );
    }
    let dir = std::path::PathBuf::from(std::env::var("LIQUID_SCENE").expect("LIQUID_SCENE=<dir with scene.txt, mesh.bin>"));
    let scene = load(&dir);
    let which = std::env::var("LIQUID_SHOT").unwrap_or_else(|_| "0".into());
    let (spurts, shot_index) = match which.strip_prefix("spurts:") {
        Some(n) => (true, n.parse::<usize>().unwrap()),
        None => (false, which.parse::<usize>().unwrap()),
    };
    let shot = scene.shots.iter().find(|s| s.index == shot_index).expect("no such shot");
    let out = std::path::PathBuf::from(std::env::var("LIQUID_OUT").unwrap_or_else(|_| "G:/liquid_offline/run".into()));
    std::fs::create_dir_all(&out).unwrap();
    let max_time = env_f("LIQUID_SCENE_MAX", 60.0);
    let slow = env_f("LIQUID_SCENE_SLOW", 1.5);
    let width = env_f("LIQUID_SCENE_WIDTH", 2560.0) as usize;
    let height = width * 9 / 16;
    let mut log = std::fs::File::create(out.join("run.txt")).unwrap();
    let mut say = |text: String| {
        println!("{text}");
        writeln!(log, "{text}").unwrap();
    };
    let solids: Vec<&str> = scene.meshes.iter().filter(|m| m.solid != 0).map(|m| m.name.as_str()).collect();
    let train: f32 = scene.spurts.iter().map(|s| s.ml).sum();
    say(format!("closed solids: {}; the spurt train {train:.2} mL", solids.join(", ")));
    say(format!(
        "films (the wetness atlas) {}; the fine layer at {} mm",
        if env_f("LIQUID_SCENE_FILMS", 1.0) > 0.5 { "on" } else { "off: every drop a particle" },
        env_f("LIQUID_SCENE_FINE", 1.5)
    ));
    say(format!(
        "scene {} shot {} ({} {}), {}: {} meshes",
        scene.pose,
        shot.index,
        shot.mode,
        shot.target,
        if spurts { "the 7-spurt train" } else { "the test jet" },
        scene.meshes.len()
    ));

    // the views: close on the target (along its normal, 26 cm), from the side of it, and the whole body
    let n = shot.target_normal;
    let tp = shot.target_point;
    let up = scene.up;
    let side = normalized(cross(up, n));
    let mut views: Vec<(String, View)> = Vec::new();
    // which views are drawn as normals (their name ends in _n) and which also in slow motion (the close ones)
    let close_eye = add(add(tp, scale(n, 0.26)), scale(up, 0.06));
    views.push(("close".into(), View::look(close_eye, tp, up, 34.0, width, height)));
    views.push(("close_n".into(), View::look(close_eye, tp, up, 34.0, width, height)));
    // the real look (in the end the semen is seen on her real skin colour): the exported colours, lit
    views.push(("close_real".into(), View::look(close_eye, tp, up, 34.0, width, height)));
    let side_eye = add(add(add(tp, scale(side, 0.30)), scale(n, 0.12)), scale(up, 0.03));
    views.push(("side".into(), View::look(side_eye, add(tp, scale(up, -0.05)), up, 40.0, width, height)));
    views.push(("side_n".into(), View::look(side_eye, add(tp, scale(up, -0.05)), up, 40.0, width, height)));
    let centre = [0.5 * (scene.bounds[0] + scene.bounds[3]), 0.5 * (scene.bounds[1] + scene.bounds[4]), 0.5 * (scene.bounds[2] + scene.bounds[5])];
    let body_dist = 2.2;
    let wide_eye = add(add(centre, scale(scene.front, body_dist)), scale(up, 0.25));
    views.push(("wide_real".into(), View::look(wide_eye, centre, up, 34.0, width, height)));
    // LIQUID_SCENE_VIEWS=<name,name,...>: only those drawn (a quick look)
    if let Ok(only) = std::env::var("LIQUID_SCENE_VIEWS") {
        let only: Vec<&str> = only.split(',').map(str::trim).collect();
        views.retain(|(name, _)| only.contains(&name.as_str()));
    }

    let tris = scene_triangles(&scene);
    let shadows = ShadowMap::new(&tris, scene.key, scene.bounds);
    // a view whose name ends in _real is drawn in the exported colours; the others in the UV checker (unless
    // LIQUID_SCENE_SHADE=lit: all in the colours)
    let backdrops: Vec<Backdrop> =
        views.iter().map(|(name, v)| Backdrop::new(&tris, v, &shadows, scene.key, shade_uv() && !name.ends_with("_real"))).collect();
    say(format!("backdrops drawn: {} triangles, {} views at {width} x {height} (the scene 2 x 2 supersampled)", tris.len(), views.len()));

    // LIQUID_SCENE_REPLAY=<a run's dir>: its parts.bin drawn again (no simulation; the films are not saved)
    if let Ok(from) = std::env::var("LIQUID_SCENE_REPLAY") {
        let bytes = std::fs::read(std::path::Path::new(&from).join("parts.bin")).expect("parts.bin");
        let mut files: Vec<std::fs::File> = views.iter().map(|(name, _)| std::fs::File::create(out.join(format!("{name}.rgb"))).unwrap()).collect();
        let mut slow_files: Vec<Option<std::fs::File>> = views
            .iter()
            .map(|(name, _)| {
                if name == "close_n" || name == "close_real" {
                    Some(std::fs::File::create(out.join(format!("{name}_slow.rgb"))).unwrap())
                } else {
                    None
                }
            })
            .collect();
        let mut at = 0usize;
        let mut frames = 0usize;
        while at + 16 <= bytes.len() {
            let t = f64::from_le_bytes(bytes[at..at + 8].try_into().unwrap());
            let flags = u32::from_le_bytes(bytes[at + 8..at + 12].try_into().unwrap());
            let n = u32::from_le_bytes(bytes[at + 12..at + 16].try_into().unwrap()) as usize;
            at += 16;
            let mut parts = Vec::with_capacity(n);
            for _ in 0..n {
                let mut q = [0.0f32; DUMP_FLOATS];
                for v in q.iter_mut() {
                    *v = f32::from_le_bytes(bytes[at..at + 4].try_into().unwrap());
                    at += 4;
                }
                parts.push(q);
            }
            if t < f64::from(env_f("LIQUID_SCENE_REPLAY_FROM", -1.0)) || t > f64::from(env_f("LIQUID_SCENE_REPLAY_TO", 1e9)) {
                continue;
            }
            let (drops, columns) = drops_of(&parts, &scene);
            for (k, (name, v)) in views.iter().enumerate() {
                let slow = flags & 2 != 0 && slow_files[k].is_some();
                if flags & 1 == 0 && !slow {
                    continue;
                }
                let none = vec![[0.0f32; 2]; v.width * v.height];
                let rgb = draw(v, &backdrops[k], &drops, &columns, &none, &scene.optics, scene.key, name.ends_with("_n"));
                if flags & 1 != 0 {
                    files[k].write_all(&rgb).unwrap();
                }
                if slow {
                    slow_files[k].as_mut().unwrap().write_all(&rgb).unwrap();
                }
            }
            frames += 1;
            if frames % 60 == 0 {
                say(format!("replayed {frames} frames, at {t:.2} s"));
            }
        }
        let views_line: Vec<String> = views.iter().map(|(n, _)| n.clone()).collect();
        say(format!("replayed {frames} frames from {from}"));
        say(format!("views {} {width} {height}", views_line.join(" ")));
        return;
    }
    unsafe {
        std::env::set_var("LIQUID_DUMP", "1");
        let mut warp = Warp::new();
        let heap = BridgeHeap::new(&warp.dev);
        // the meshes as the bridge hands them: one slot, bottom level and record each; the floor last
        let mut gpu: Vec<Mesh> = Vec::new();
        let mut blas = Vec::new();
        for (slot, m) in scene.meshes.iter().enumerate() {
            let mesh = Mesh::with_normals(&warp, &heap, slot as u32, m.pos.clone(), m.nrm.clone(), m.idx.clone(), m.uv.clone());
            blas.push(warp.blas(mesh.gpu_positions.GetGPUVirtualAddress(), (m.pos.len() / 3) as u32, 12, Some((mesh.gpu_indices.GetGPUVirtualAddress(), m.idx.len() as u32))));
            gpu.push(mesh);
        }
        let (cx, cz, fy) = (centre[0], centre[2], scene.floor_y);
        let f = 3.0;
        let floor = Mesh::new(
            &warp,
            &heap,
            scene.meshes.len() as u32,
            vec![cx - f, fy, cz - f, cx + f, fy, cz - f, cx + f, fy, cz + f, cx - f, fy, cz + f],
            [0.0, 1.0, 0.0],
            vec![0, 2, 1, 0, 3, 2],
            vec![0.0, 0.0, 1.0, 0.0, 1.0, 1.0, 0.0, 1.0],
        );
        blas.push(warp.blas(floor.gpu_positions.GetGPUVirtualAddress(), 4, 12, Some((floor.gpu_indices.GetGPUVirtualAddress(), 6))));
        warp.run();
        let identity = [1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0];
        let mut instances: Vec<(&ID3D12Resource, u32, u32, [f32; 12])> = Vec::new();
        for (slot, m) in scene.meshes.iter().enumerate() {
            let mask = if m.class == "hair" { 0x10 } else { 0x01 };
            instances.push((&blas[slot].0, slot as u32, mask, identity));
        }
        instances.push((&blas[scene.meshes.len()].0, scene.meshes.len() as u32, 0x04, identity));
        let (tlas, _scratch, _inst) = warp.tlas_many(&instances);
        warp.run();
        let count = scene.meshes.len() + 1;
        let mut records = vec![0u32; RECORD_WORDS * count];
        for slot in 0..count {
            let at = slot * RECORD_WORDS;
            records[at + 1] = slot as u32;
            records[at + 7] = 4;
            for row in 0..3 {
                for col in 0..4 {
                    records[at + 112 / 4 + row * 4 + col] = identity[row * 4 + col].to_bits();
                    records[at + 160 / 4 + row * 4 + col] = identity[row * 4 + col].to_bits();
                }
            }
        }
        let table = upload(&warp.dev, as_bytes(&records));
        let mut owners: Vec<LqRecordOwner> = scene.meshes.iter().enumerate().map(|(slot, m)| gpu[slot].owner(m.id, slot as u32)).collect();
        owners.push(floor.owner(FLOOR_ID, scene.meshes.len() as u32));
        assert_eq!(lq_create(&heap.create_info(&warp)), LQ_OK);
        for m in &scene.meshes {
            assert_eq!(lq_set_mesh(m.id, m.solid, m.profile), LQ_OK);
        }
        assert_eq!(lq_set_mesh(FLOOR_ID, 0, scene.floor_profile), LQ_OK);
        // the game's settings (LiquidSystem.cs), the wetness atlas and the film flow on, no surface for Unity
        let mut settings = [0.0f32; 23];
        settings[..18].copy_from_slice(&[1.0, 4096.0, 0.005, 480.0, 16.0, 3.0, 8.0, 0.0, 0.1, 15.0, 200.0, -50.0, 0.05, 0.8, 0.0, 0.0, 1.0, 1.0]);
        // LIQUID_SCENE_FILMS=0: no wetness atlas, no films (the film is another state of the matter, a liquid left
        // in it leaves the particles' physics; the physics checks keep every drop of it a particle however thin)
        let films = env_f("LIQUID_SCENE_FILMS", 1.0);
        settings[16] = films;
        settings[18] = films;
        // LIQUID_SCENE_FINE=<mm>: the fine layer's spacing (0.25 - 2.5 mm), the liquids that ask for it at it (more
        // particles); LIQUID_SCENE_FINE_CAP its most particles (65536; 262144 at most): 2026-11-04, as many
        // particles as the MPM coach's (0.25 mm), to see whether the engine's pieces come from too few
        let fine = env_f("LIQUID_SCENE_FINE", 1.5);
        settings[19] = fine;
        settings[20] = env_f("LIQUID_SCENE_FINE_CAP", 65536.0);
        settings[21] = 0.0;
        settings[22] = 0.0;
        assert_eq!(lq_settings(settings.as_ptr(), 23), LQ_OK);
        // LIQUID_TYPE_SET=<type>:<index>=<value>,...;<type>:... overrides the rule pack's values (the unmeasured ones tried
        // by experience: e.g. 1:18=20,19=100,20=40 the coagulum's network)
        let overrides = std::env::var("LIQUID_TYPE_SET").unwrap_or_default();
        for (i, name, v) in &scene.types {
            let mut v = v.clone();
            if v.len() > 15 && v[15] > 0.0 {
                v[15] = fine; // a liquid that asks for the fine layer: at its spacing
            }
            for group in overrides.split(';').filter(|g| !g.is_empty()) {
                let (t, list) = group.split_once(':').expect("LIQUID_TYPE_SET: <type>:<index>=<value>,...");
                if t.parse::<usize>().ok() != Some(*i) {
                    continue;
                }
                for pair in list.split(',') {
                    let (k, x) = pair.split_once('=').unwrap();
                    let k: usize = k.parse().unwrap();
                    if v.len() <= k {
                        v.resize(k + 1, 0.0);
                    }
                    v[k] = x.parse().unwrap();
                }
                say(format!("liquid {i} ({name}) set: {list}"));
            }
            assert_eq!(lq_set_type(*i as i32, v.as_ptr(), v.len() as i32), LQ_OK);
        }
        for (i, v) in &scene.wetting {
            assert_eq!(lq_set_wetting(*i as i32, v.as_ptr(), v.len() as i32), LQ_OK);
        }
        let cam = Camera::new(close_eye, tp, up, 64, 36);
        let boxes = scene.bounds.to_vec();

        // the emission: a frame's emitter (rate L/s, speed m/s) at simulated time t, and when it all ends
        let end_of_emission = if spurts {
            scene.spurts.iter().map(|s| s.start + s.seconds).fold(0.0f32, f32::max)
        } else {
            scene.jet.1
        };
        let emitter_at = |t: f32| -> Option<(i32, f32, f32)> {
            if spurts {
                for s in &scene.spurts {
                    if t >= s.start && t < s.start + s.seconds {
                        let v = s.peak * (std::f32::consts::PI * (t - s.start) / s.seconds).sin();
                        return Some((s.kind, scene.opening * v * 1000.0, v.max(0.05)));
                    }
                }
                None
            } else if t < scene.jet.1 {
                Some((scene.jet.3, scene.jet.0, shot.speed))
            } else {
                None
            }
        };

        // the frame loop: simulated frames of 1 / 240 s while anything is emitted or flies fast, 1 / 60 after; drawn
        // every 1 / 30 s (and every 1 / 240 s during the first `slow` seconds, the slow-motion clip)
        let mut files: Vec<std::fs::File> = views.iter().map(|(name, _)| std::fs::File::create(out.join(format!("{name}.rgb"))).unwrap()).collect();
        let slow_view = |name: &str| name == "close_n" || name == "close_real";
        let mut slow_files: Vec<Option<std::fs::File>> = views
            .iter()
            .map(|(name, _)| if slow_view(name) { Some(std::fs::File::create(out.join(format!("{name}_slow.rgb"))).unwrap()) } else { None })
            .collect();
        let mut drawn = [0usize, 0usize];
        let mut saved = std::io::BufWriter::new(std::fs::File::create(out.join("parts.bin")).unwrap());
        let (mut t, mut f) = (0.0f64, 0i32);
        let mut next_draw = 0.0f64;
        let mut next_slow = 0.0f64;
        let mut history: Vec<(f64, f32, f32, f32)> = Vec::new(); // t, fastest, mean speed, centroid height
        let window = 2.0f64;
        let mut outliers = 0usize;
        let started = std::time::Instant::now();
        let ended: String = loop {
            let fast = history.last().map_or(true, |h| h.1 > 0.3);
            let dt = if (t as f32) < end_of_emission + 0.2 || fast { 1.0 / 240.0 } else { 1.0 / 60.0 };
            let mut e = [0.0f32; 16];
            let emitting = emitter_at(t as f32);
            if let Some((kind, rate, speed)) = emitting {
                e[0] = 1.0;
                e[1] = kind as f32;
                e[2..5].copy_from_slice(&shot.pos);
                e[5..8].copy_from_slice(&shot.dir);
                e[8] = rate;
                e[9] = speed;
                e[10] = scene.jet.2;
            }
            let emitters: &[f32] = if emitting.is_some() { &e } else { &[] };
            frame_at(&mut warp, &heap, &owners, table.GetGPUVirtualAddress(), tlas.GetGPUVirtualAddress(), f, t, emitters, &boxes, &cam);
            f += 1;
            t += dt;
            // the particles as last copied back (a frame late)
            let parts: Vec<_> = dump(0).into_iter().chain(dump(1)).chain(dump(2)).collect();
            let (mut fastest, mut speed_sum, mut mass_sum, mut height_sum) = (0.0f32, 0.0f32, 0.0f32, 0.0f32);
            for q in &parts {
                let v = (q[10] * q[10] + q[11] * q[11] + q[12] * q[12]).sqrt();
                fastest = fastest.max(v);
                speed_sum += v * q[4];
                mass_sum += q[4];
                height_sum += q[1] * q[4];
            }
            let mean = speed_sum / mass_sum.max(1e-12);
            history.push((t, fastest, mean, height_sum / mass_sum.max(1e-12)));
            // LIQUID_SCENE_EJECT=1: up to a second after the emission, each frame with free particles flying away from the body
            // (out along the target's normal faster than 0.3 m/s): how many, the fastest, and the frame's surface events
            if std::env::var_os("LIQUID_SCENE_EJECT").is_some() && (t as f32) < end_of_emission + 1.0 {
                let away: Vec<f32> = parts
                    .iter()
                    .filter(|q| q[3] == 1.0)
                    .map(|q| q[10] * shot.target_normal[0] + q[11] * shot.target_normal[1] + q[12] * shot.target_normal[2])
                    .filter(|v| *v > 0.3)
                    .collect();
                if !away.is_empty() {
                    let mut stats = [0i32; kks_liquid::state::STAT_COUNT];
                    let mut ms = [0f32; kks_liquid::state::MS_COUNT];
                    lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32);
                    use kks_liquid::gpu::counter as k;
                    let free = parts.iter().filter(|q| q[3] == 1.0).count();
                    say(format!(
                        "  t {t:.4} s: {} of {free} free flying away (fastest {:.2} m/s out); frame: hits {}, attached new {}, detached {} (edge {}, pulled {}, inside {}), pushed {}, crossings {}",
                        away.len(),
                        away.iter().fold(0.0f32, |a, b| a.max(*b)),
                        stats[k::HITS],
                        stats[k::ATTACHED_NEW],
                        stats[k::DETACHED],
                        stats[k::DETACH_EDGE],
                        stats[k::DETACH_PULLED],
                        stats[k::DETACH_INSIDE],
                        stats[k::PUSHED],
                        stats[k::CROSSINGS]
                    ));
                }
            }
            // particles far from the liquid's body (25 mm from its centroid, by mass): when one more is out there, which one,
            // and the frame's push-outs and surface crossings (the lone beads round an impact)
            if mass_sum > 0.0 && t as f32 > 0.05 {
                let c = [0, 1, 2].map(|k| parts.iter().map(|q| q[k] * q[4]).sum::<f32>() / mass_sum);
                let far: Vec<&[f32; DUMP_FLOATS]> = parts
                    .iter()
                    .filter(|q| ((q[0] - c[0]).powi(2) + (q[1] - c[1]).powi(2) + (q[2] - c[2]).powi(2)).sqrt() > 0.025)
                    .collect();
                if far.len() > outliers {
                    let mut stats = [0i32; kks_liquid::state::STAT_COUNT];
                    let mut ms = [0f32; kks_liquid::state::MS_COUNT];
                    lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32);
                    let list: Vec<String> = far
                        .iter()
                        .take(6)
                        .map(|q| {
                            let d = ((q[0] - c[0]).powi(2) + (q[1] - c[1]).powi(2) + (q[2] - c[2]).powi(2)).sqrt();
                            let v = (q[10] * q[10] + q[11] * q[11] + q[12] * q[12]).sqrt();
                            format!(
                                "[{} {:.0} mm away, {:.2} m/s, pushed-flag {}, mesh {}]",
                                if q[3] == 2.0 { "attached" } else { "free" },
                                d * 1e3,
                                v,
                                (q[13] as u32 >> 13) & 1,
                                q[14] as u32
                            )
                        })
                        .collect();
                    say(format!(
                        "  t {t:.3} s: {} far from the body (was {outliers}); this frame pushed out {}, crossings {}: {}",
                        far.len(),
                        stats[kks_liquid::gpu::counter::PUSHED],
                        stats[kks_liquid::gpu::counter::CROSSINGS],
                        list.join(" ")
                    ));
                }
                outliers = far.len();
            }
            let draw_now = t >= next_draw;
            let slow_now = (t as f32) <= slow && t >= next_slow;
            if draw_now || slow_now {
                // the particles of each drawn frame, for LIQUID_SCENE_REPLAY (the renderer changed without simulating again)
                {
                    let flags = u32::from(draw_now) | (u32::from(slow_now) << 1);
                    let mut bytes = Vec::with_capacity(16 + parts.len() * DUMP_FLOATS * 4);
                    bytes.extend_from_slice(&t.to_le_bytes());
                    bytes.extend_from_slice(&flags.to_le_bytes());
                    bytes.extend_from_slice(&(parts.len() as u32).to_le_bytes());
                    for q in &parts {
                        for v in q {
                            bytes.extend_from_slice(&v.to_le_bytes());
                        }
                    }
                    saved.write_all(&bytes).unwrap();
                }
                let drawing = std::time::Instant::now();
                let (drops, columns) = drops_of(&parts, &scene);
                // the films where each view's pixels are: the meshes' rectangles in the atlas now (its packing may change)
                let size = {
                    let (mut w, mut h, mut e, mut g) = (0, 0, 0, 0);
                    lq_get_atlas(&mut w, &mut h, &mut e, &mut g);
                    w.max(0) as u32
                };
                let mut rects: Vec<Option<(u32, u32, u32, u32)>> = scene.meshes.iter().map(|m| rect_of(m.id, size)).collect();
                rects.push(rect_of(FLOOR_ID, size));
                let films = films_for(&warp, &backdrops, &rects);
                for (k, (name, v)) in views.iter().enumerate() {
                    // the slow-motion clips: the close views only
                    if !draw_now && !slow_view(name) {
                        continue;
                    }
                    let rgb = draw(v, &backdrops[k], &drops, &columns, &films[k], &scene.optics, scene.key, name.ends_with("_n"));
                    if draw_now {
                        files[k].write_all(&rgb).unwrap();
                    }
                    if slow_now {
                        if let Some(file) = slow_files[k].as_mut() {
                            file.write_all(&rgb).unwrap();
                        }
                    }
                }
                if draw_now {
                    drawn[0] += 1;
                    next_draw += 1.0 / 30.0;
                    if drawn[0] % 30 == 1 {
                        say(format!("drawn frame {} at {t:.2} s in {:.2} s", drawn[0], drawing.elapsed().as_secs_f32()));
                    }
                }
                if slow_now {
                    drawn[1] += 1;
                    next_slow += 1.0 / 240.0;
                }
            }
            if f % 60 == 0 {
                say(format!("t {t:.2} s: {} particles, fastest {:.1} mm/s, mean {:.2} mm/s", parts.len(), fastest * 1e3, mean * 1e3));
                if t as f32 > end_of_emission {
                    say(layer_stats(&parts));
                }
                let mut stats = [0i32; kks_liquid::state::STAT_COUNT];
                let mut ms = [0f32; kks_liquid::state::MS_COUNT];
                lq_get_stats(stats.as_mut_ptr(), stats.len() as i32, ms.as_mut_ptr(), ms.len() as i32);
                use kks_liquid::state::*;
                let ml = |i: usize| f64::from(stats[i]) * 1e-3;
                say(format!(
                    "  volume: emitted {:.3} mL = particles {:.3} + films {:.3} + soaked {:.3} + residue {:.3} + evaporated {:.3} + lost {:.3}",
                    ml(STAT_VOL_EMITTED),
                    ml(STAT_VOL_PARTICLES),
                    ml(STAT_VOL_FILM),
                    ml(STAT_VOL_SOAKED),
                    ml(STAT_VOL_RESIDUE),
                    ml(STAT_VOL_EVAPORATED),
                    ml(STAT_VOL_LOST)
                ));
            }
            // the end: settled (emission over, nothing faster than 2 mm/s for the last window), a non-decaying oscillation
            // (three windows whose peaks of the mean speed do not fall, all slow), or the cap
            if (t as f32) > end_of_emission + 0.5 && t > window {
                let recent: Vec<_> = history.iter().filter(|h| h.0 > t - window).collect();
                if recent.iter().all(|h| h.1 < 0.002) {
                    break format!("settled: nothing faster than 2 mm/s for {window} s, at {t:.2} s");
                }
                if t > 3.0 * window + f64::from(end_of_emission) {
                    let peak = |a: f64, b: f64| history.iter().filter(|h| h.0 > a && h.0 <= b).map(|h| h.2).fold(0.0f32, f32::max);
                    let (p1, p2, p3) = (peak(t - 3.0 * window, t - 2.0 * window), peak(t - 2.0 * window, t - window), peak(t - window, t));
                    if p3 < 0.005 && p3 > 0.9 * p2 && p2 > 0.9 * p1 && p3 > 1e-4 {
                        break format!(
                            "a non-decaying oscillation: the mean speed's peaks {:.3} / {:.3} / {:.3} mm/s over the last three {window} s windows, at {t:.2} s",
                            p1 * 1e3,
                            p2 * 1e3,
                            p3 * 1e3
                        );
                    }
                }
            }
            if t as f32 >= max_time {
                break format!("the cap: {max_time} s of simulated time");
            }
            if started.elapsed().as_secs() > 4 * 3600 {
                break format!("the wall-clock cap (4 h), at {t:.2} s");
            }
        };
        say(format!("ended: {ended}; {} frames drawn at 30 / s, {} slow-motion frames at 240 / s; {f} simulated frames", drawn[0], drawn[1]));
        let mut volume = 0.0f32;
        for q in dump(0).into_iter().chain(dump(1)).chain(dump(2)) {
            volume += q[4] / 1020.0;
        }
        say(format!("{:.3} mL in particles at the end (films on the atlas not counted)", volume * 1e6));
        let views_line: Vec<String> = views.iter().map(|(n, _)| n.clone()).collect();
        say(format!("views {} {width} {height}", views_line.join(" ")));
        assert_eq!(lq_destroy(), LQ_OK);
    }
}

/// The symmetric 3 x 3 matrix's eigenvalues and unit eigenvectors (Jacobi rotations), largest first
fn eigen3(m: [[f32; 3]; 3]) -> ([f32; 3], [[f32; 3]; 3]) {
    let mut a = m.map(|r| r.map(f64::from));
    let mut v = [[1.0f64, 0.0, 0.0], [0.0, 1.0, 0.0], [0.0, 0.0, 1.0]];
    for _ in 0..12 {
        let off = a[0][1] * a[0][1] + a[0][2] * a[0][2] + a[1][2] * a[1][2];
        if off < 1e-30 {
            break;
        }
        for (p, q) in [(0usize, 1usize), (0, 2), (1, 2)] {
            if a[p][q].abs() < 1e-30 {
                continue;
            }
            let theta = (a[q][q] - a[p][p]) / (2.0 * a[p][q]);
            let t = theta.signum() / (theta.abs() + (theta * theta + 1.0).sqrt());
            let (c, sn) = (1.0 / (t * t + 1.0).sqrt(), t / (t * t + 1.0).sqrt());
            for row in a.iter_mut() {
                let (akp, akq) = (row[p], row[q]);
                row[p] = c * akp - sn * akq;
                row[q] = sn * akp + c * akq;
            }
            let (rp, rq) = (a[p], a[q]);
            a[p] = std::array::from_fn(|k| c * rp[k] - sn * rq[k]);
            a[q] = std::array::from_fn(|k| sn * rp[k] + c * rq[k]);
            for row in v.iter_mut() {
                let (vp, vq) = (row[p], row[q]);
                row[p] = c * vp - sn * vq;
                row[q] = sn * vp + c * vq;
            }
        }
    }
    let mut order = [0usize, 1, 2];
    order.sort_by(|&x, &y| a[y][y].partial_cmp(&a[x][x]).unwrap_or(std::cmp::Ordering::Equal));
    let values = order.map(|k| a[k][k] as f32);
    let vectors = order.map(|k| normalized([v[0][k] as f32, v[1][k] as f32, v[2][k] as f32]));
    (values, vectors)
}

/// The particles as drops to draw; a column of the layer a disc of its footprint (area V / H, a little wider so neighbours
/// meet) and its height, from the surface up. A free particle (the MPM solver's all are) an ellipsoid shaped by where its
/// neighbours lie within two spacings (anisotropic kernels, Yu and Turk 2013): their weighted covariance's axes, the
/// lengths as its standard deviations (the longest at most 4 x the shortest), the volume 1.5 x the particle's so that
/// neighbours meet; the centre drawn half way to its neighbours' weighted mean (their smoothing). A string of particles
/// becomes a thread, a sheet a flat layer, a lone particle a round drop of its own volume (it was a sphere 0.75 V^(1/3) in
/// radius whatever lay round it: 1.8 x its volume, a bead on every particle)
fn drops_of(parts: &[[f32; DUMP_FLOATS]], scene: &Scene) -> (Vec<Drop>, Vec<Column>) {
    let d = env_f("LIQUID_SCENE_FINE", 1.5) * 1e-3;
    let (mut drops, mut columns) = (Vec::new(), Vec::new());
    let reach = 2.0 * d;
    let free: Vec<usize> = (0..parts.len()).filter(|&i| parts[i][3] != 2.0).collect();
    let cell = |p: &[f32; DUMP_FLOATS]| -> (i32, i32, i32) { ((p[0] / reach).floor() as i32, (p[1] / reach).floor() as i32, (p[2] / reach).floor() as i32) };
    let mut grid: std::collections::HashMap<(i32, i32, i32), Vec<usize>> = std::collections::HashMap::new();
    for &i in &free {
        grid.entry(cell(&parts[i])).or_default().push(i);
    }
    for q in parts {
        let kind = (q[13] as u32 & 0xF) as usize;
        let rho = scene.types.iter().find(|t| t.0 == kind).map_or(1020.0, |t| t.2[0]);
        let volume = q[4] / rho;
        if q[3] == 2.0 {
            // the fine layer's smallest smoothing length 2 d (LayerParams.x); its column on the surface under the particle
            let height = q[5].max(1e-5);
            let n = normalized([q[15], q[16], q[17]]);
            let spacing = 2.0 * (volume / (std::f32::consts::PI * height)).sqrt();
            let reach = (2.5 * spacing).clamp(1.5 * d, 8.0 * d);
            columns.push(Column { x: sub([q[0], q[1], q[2]], scale(n, 0.5 * d)), n, v: volume, h: reach, height, kind });
        } else {
            let x = [q[0], q[1], q[2]];
            let (cx, cy, cz) = cell(q);
            let (mut sum_w, mut mean) = (0.0f32, [0.0f32; 3]);
            let mut near: Vec<([f32; 3], f32)> = Vec::new();
            for gx in cx - 1..=cx + 1 {
                for gy in cy - 1..=cy + 1 {
                    for gz in cz - 1..=cz + 1 {
                        for &j in grid.get(&(gx, gy, gz)).map_or(&[][..], |v| &v[..]) {
                            let y = [parts[j][0], parts[j][1], parts[j][2]];
                            let r = dot(sub(y, x), sub(y, x)).sqrt();
                            if r >= reach || std::ptr::eq(&parts[j], q) {
                                continue;
                            }
                            let w = 1.0 - (r / reach).powi(3);
                            sum_w += w;
                            mean = add(mean, scale(y, w));
                            near.push((y, w));
                        }
                    }
                }
            }
            let own = (3.0 * volume / (4.0 * std::f32::consts::PI)).cbrt(); // a sphere of its own volume
            if near.len() < 2 {
                // alone (or one neighbour): a round drop of its own volume
                drops.push(Drop {
                    centre: x,
                    axes: [[1.0, 0.0, 0.0], [0.0, 1.0, 0.0], [0.0, 0.0, 1.0]],
                    radii: [own; 3],
                    kind,
                    reach: KERNEL_REACH,
                    amp: 1.0,
                });
                continue;
            }
            // itself counted too (weight 1): the mean and covariance of it and its neighbours
            let total = sum_w + 1.0;
            let mean = scale(add(mean, x), 1.0 / total);
            let mut cov = [[0.0f32; 3]; 3];
            for (y, w) in near.iter().copied().chain(std::iter::once((x, 1.0))) {
                let e = sub(y, mean);
                for a in 0..3 {
                    for b in 0..3 {
                        cov[a][b] += w * e[a] * e[b] / total;
                    }
                }
            }
            let (values, vectors) = eigen3(cov);
            let sd0 = values[0].max(0.0).sqrt().max(1e-6);
            let sds = values.map(|v| v.max(0.0).sqrt().max(sd0 / 4.0));
            let geo = (sds[0] * sds[1] * sds[2]).cbrt();
            let field = std::env::var("LIQUID_SCENE_SURFACE").ok().is_none_or(|v| v != "splat");
            let inflated = own * if field { 1.0 } else { 1.5f32.cbrt() };
            let radii = sds.map(|s| inflated * s / geo);
            let lambda = env_f("LIQUID_SCENE_SMOOTH", 0.5).clamp(0.0, 1.0);
            let centre = add(scale(x, 1.0 - lambda), scale(mean, lambda));
            // in a cluster the kernel as wide as the simulation resolves (LIQUID_SCENE_SMOOTH_LEN, default two spacings: the MPM
            // grid's cell), its height lowered so that its liquid counts once: what the grid cannot resolve (the 1 - 2 mm folds
            // surface tension would level within a second) is not drawn
            let geo_r = (radii[0] * radii[1] * radii[2]).cbrt().max(1e-7);
            let reach = KERNEL_REACH.max(env_f("LIQUID_SCENE_SMOOTH_LEN", 2.0) * d / geo_r);
            let amp = (KERNEL_REACH / reach).powi(3);
            drops.push(Drop { centre, axes: vectors, radii, kind, reach, amp });
        }
    }
    (drops, columns)
}

/// The attached layer's shape: its columns' volume and height (quartiles), footprint radius sqrt(V / (pi H)), and how far
/// each is from its nearest neighbour against their two footprints (over 1: apart, a bead of its own)
fn layer_stats(parts: &[[f32; DUMP_FLOATS]]) -> String {
    let cols: Vec<&[f32; DUMP_FLOATS]> = parts.iter().filter(|q| q[3] == 2.0).collect();
    let free = parts.iter().filter(|q| q[3] == 1.0).count();
    if cols.is_empty() {
        return format!("  layer: no columns ({free} free)");
    }
    let q = |mut v: Vec<f32>| -> String {
        v.sort_by(|a, b| a.partial_cmp(b).unwrap());
        let at = |f: f32| v[((v.len() - 1) as f32 * f) as usize];
        format!("{:.2} / {:.2} / {:.2}", at(0.1), at(0.5), at(0.9))
    };
    let vol: Vec<f32> = cols.iter().map(|c| c[4] / 1020.0 * 1e9).collect(); // uL
    let h: Vec<f32> = cols.iter().map(|c| c[5] * 1e3).collect(); // mm
    let foot = |c: &[f32; DUMP_FLOATS]| ((c[4] / 1020.0) / (std::f32::consts::PI * c[5].max(1e-5))).sqrt();
    let feet: Vec<f32> = cols.iter().map(|c| foot(c) * 1e3).collect();
    let zero_h = cols.iter().filter(|c| c[5] <= 1e-5).count();
    let mut gaps = Vec::new();
    for (i, a) in cols.iter().enumerate() {
        let mut best = (f32::INFINITY, 0usize);
        for (j, b) in cols.iter().enumerate() {
            if i != j {
                let d = ((a[0] - b[0]).powi(2) + (a[1] - b[1]).powi(2) + (a[2] - b[2]).powi(2)).sqrt();
                if d < best.0 {
                    best = (d, j);
                }
            }
        }
        if best.0.is_finite() {
            gaps.push(best.0 / (foot(a) + foot(cols[best.1])).max(1e-6));
        }
    }
    let apart = gaps.iter().filter(|g| **g > 1.0).count();
    format!(
        "  layer: {} columns ({free} free, {zero_h} with no height yet), volume {} uL, H {} mm, footprint radius {} mm; nearest / both footprints {} ({apart} apart)",
        cols.len(),
        q(vol),
        q(h),
        q(feet),
        if gaps.is_empty() { "-".into() } else { q(gaps) }
    )
}

/// One frame through the C ABI at simulated time t (frame_boxes' time is the frame number's)
#[allow(clippy::too_many_arguments)]
unsafe fn frame_at(warp: &mut Warp, heap: &BridgeHeap, owners: &[LqRecordOwner], records: u64, tlas: u64, f: i32, t: f64, emitters: &[f32], boxes: &[f32], cam: &Camera) {
    let n = (emitters.len() / 16) as i32;
    let m = (boxes.len() / 6) as i32;
    assert_eq!(lq_commit(f, t, n, emitters.as_ptr(), m, if m > 0 { boxes.as_ptr() } else { std::ptr::null() }), LQ_OK);
    let input = LqFrame {
        list: warp.list.as_raw(),
        heap: heap.heap.as_raw(),
        owners: owners.as_ptr(),
        tlas,
        records,
        owner_count: owners.len() as u32,
        record_count: owners.len() as u32,
        slot: (f % 3) as u32,
        frame: f,
        camera: 1,
        depth_readable: 0,
        depth_width: cam.width,
        depth_height: cam.height,
        bottom_up: 0,
        view_proj_valid: 1,
        camera_pos: cam.eye,
        view_proj: cam.view_proj,
        inv_gpu_view_proj: inverse(&cam.view_proj),
    };
    assert_eq!(lq_record(&input), LQ_OK);
    assert_eq!(lq_end_frame(warp.list.as_raw()), LQ_OK);
    warp.run();
    assert_eq!(warp.check(&format!("frame {f}")), 0, "the debug layer reported errors in frame {f}");
}
