//! What the checks share for looking at what they rendered (LIQUID_IMAGES): a camera as the bridge hands one over, one
//! frame through the C ABI, the liquid surface's previews and the wetness atlas' films as PNGs.

use crate::common::*;
use kks_liquid::abi::{LqFrame, LqRecordOwner};
use kks_liquid::*;
use std::mem::ManuallyDrop;
use std::sync::atomic::{AtomicBool, Ordering};
use windows::core::Interface;
use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;

/// Whether frames hand the liquid a scene depth (floor_depth made one): what the game does
pub static SCENE_DEPTH: AtomicBool = AtomicBool::new(false);

/// The scene's depth as the game's depth copy holds it, for a camera over the floor y = 0 alone: per texel the floor's
/// device depth (reversed Z, 0 where the ray misses it), an R32_FLOAT texture in the heap's depth slot; frames hand it
/// over from now on (SCENE_DEPTH)
pub fn floor_depth(warp: &mut Warp, heap: &BridgeHeap, cam: &Camera) -> ID3D12Resource {
    let (w, h) = (cam.width, cam.height);
    let pitch = (w * 4).div_ceil(256) * 256;
    let mut bytes = vec![0u8; (pitch * h) as usize];
    let aspect = w as f32 / h as f32;
    for y in 0..h {
        for x in 0..w {
            let nx = (x as f32 + 0.5) / w as f32 * 2.0 - 1.0;
            let ny = 1.0 - (y as f32 + 0.5) / h as f32 * 2.0;
            let (vx, vy) = (nx * aspect / cam.f, ny / cam.f);
            let d = [0usize, 1, 2].map(|c| cam.axes[0][c] * vx + cam.axes[1][c] * vy - cam.axes[2][c]);
            let mut depth = 0.0f32;
            if d[1] < -1e-6 {
                let t = -cam.eye[1] / d[1];
                let p = [cam.eye[0] + d[0] * t, 0.0, cam.eye[2] + d[2] * t, 1.0];
                let row = |r: usize| (0..4).map(|c| cam.view_proj[r * 4 + c] * p[c]).sum::<f32>();
                let (z, wc) = (row(2), row(3));
                if wc > 1e-6 {
                    depth = z / wc;
                }
            }
            let at = (y * pitch + x * 4) as usize;
            bytes[at..at + 4].copy_from_slice(&depth.to_le_bytes());
        }
    }
    let staging = upload(&warp.dev, &bytes);
    unsafe {
        let props = D3D12_HEAP_PROPERTIES { Type: D3D12_HEAP_TYPE_DEFAULT, ..Default::default() };
        let desc = D3D12_RESOURCE_DESC {
            Dimension: D3D12_RESOURCE_DIMENSION_TEXTURE2D,
            Width: u64::from(w),
            Height: h,
            DepthOrArraySize: 1,
            MipLevels: 1,
            Format: DXGI_FORMAT_R32_FLOAT,
            SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
            Layout: D3D12_TEXTURE_LAYOUT_UNKNOWN,
            Flags: D3D12_RESOURCE_FLAG_NONE,
            ..Default::default()
        };
        let mut tex: Option<ID3D12Resource> = None;
        warp.dev.CreateCommittedResource(&props, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_COPY_DEST, None, &mut tex).unwrap();
        let tex = tex.unwrap();
        let dst = D3D12_TEXTURE_COPY_LOCATION {
            pResource: ManuallyDrop::new(Some(tex.clone())),
            Type: D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX,
            Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 { SubresourceIndex: 0 },
        };
        let src = D3D12_TEXTURE_COPY_LOCATION {
            pResource: ManuallyDrop::new(Some(staging.clone())),
            Type: D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT,
            Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 {
                PlacedFootprint: D3D12_PLACED_SUBRESOURCE_FOOTPRINT {
                    Offset: 0,
                    Footprint: D3D12_SUBRESOURCE_FOOTPRINT { Format: DXGI_FORMAT_R32_FLOAT, Width: w, Height: h, Depth: 1, RowPitch: pitch },
                },
            },
        };
        warp.list.CopyTextureRegion(&dst, 0, 0, 0, &src, None);
        let barrier = D3D12_RESOURCE_BARRIER {
            Type: D3D12_RESOURCE_BARRIER_TYPE_TRANSITION,
            Flags: D3D12_RESOURCE_BARRIER_FLAG_NONE,
            Anonymous: D3D12_RESOURCE_BARRIER_0 {
                Transition: ManuallyDrop::new(D3D12_RESOURCE_TRANSITION_BARRIER {
                    pResource: ManuallyDrop::new(Some(tex.clone())),
                    Subresource: D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,
                    StateBefore: D3D12_RESOURCE_STATE_COPY_DEST,
                    StateAfter: D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE,
                }),
            },
        };
        warp.list.ResourceBarrier(&[barrier]);
        warp.run();
        let srv = D3D12_SHADER_RESOURCE_VIEW_DESC {
            Format: DXGI_FORMAT_R32_FLOAT,
            ViewDimension: D3D12_SRV_DIMENSION_TEXTURE2D,
            Shader4ComponentMapping: D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING,
            Anonymous: D3D12_SHADER_RESOURCE_VIEW_DESC_0 { Texture2D: D3D12_TEX2D_SRV { MipLevels: 1, ..Default::default() } },
        };
        warp.dev.CreateShaderResourceView(&tex, Some(&srv), heap.at(heap.layout.depth));
        SCENE_DEPTH.store(true, Ordering::Relaxed);
        tex
    }
}

/// Row-major 4 x 4 product a b
pub fn mul(a: &[f32; 16], b: &[f32; 16]) -> [f32; 16] {
    let mut out = [0.0f32; 16];
    for r in 0..4 {
        for c in 0..4 {
            out[r * 4 + c] = (0..4).map(|k| a[r * 4 + k] * b[k * 4 + c]).sum();
        }
    }
    out
}

/// Row-major 4 x 4 inverse (Gauss-Jordan; the camera's matrices are well conditioned)
pub fn inverse(m: &[f32; 16]) -> [f32; 16] {
    let mut a = [[0.0f64; 8]; 4];
    for r in 0..4 {
        for c in 0..4 {
            a[r][c] = f64::from(m[r * 4 + c]);
        }
        a[r][4 + r] = 1.0;
    }
    for col in 0..4 {
        let pivot = (col..4).max_by(|&x, &y| a[x][col].abs().total_cmp(&a[y][col].abs())).unwrap();
        a.swap(col, pivot);
        let p = a[col][col];
        for v in a[col].iter_mut() {
            *v /= p;
        }
        for r in 0..4 {
            if r != col {
                let f = a[r][col];
                for c in 0..8 {
                    a[r][c] -= f * a[col][c];
                }
            }
        }
    }
    let mut out = [0.0f32; 16];
    for r in 0..4 {
        for c in 0..4 {
            out[r * 4 + c] = a[r][4 + c] as f32;
        }
    }
    out
}

pub fn dot(a: [f32; 3], b: [f32; 3]) -> f32 {
    a[0] * b[0] + a[1] * b[1] + a[2] * b[2]
}

pub fn normalized(a: [f32; 3]) -> [f32; 3] {
    let l = dot(a, a).sqrt();
    a.map(|v| v / l)
}

/// A camera as the bridge hands it over: its GPU view-projection (60 degrees up and down, reversed Z: near 1 cm -> 1, far
/// 100 m -> 0), its place and axes (camera space x right, y up, z back), and the picture's size
pub struct Camera {
    pub eye: [f32; 3],
    pub axes: [[f32; 3]; 3],
    pub f: f32,
    pub width: u32,
    pub height: u32,
    pub view_proj: [f32; 16],
}

impl Camera {
    pub fn new(eye: [f32; 3], target: [f32; 3], up: [f32; 3], width: u32, height: u32) -> Camera {
        let cross = |a: [f32; 3], b: [f32; 3]| [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
        let z = normalized([eye[0] - target[0], eye[1] - target[1], eye[2] - target[2]]);
        let x = normalized(cross(up, z));
        let y = cross(z, x);
        let view = [x[0], x[1], x[2], -dot(x, eye), y[0], y[1], y[2], -dot(y, eye), z[0], z[1], z[2], -dot(z, eye), 0.0, 0.0, 0.0, 1.0];
        let f = 1.0 / 30.0f32.to_radians().tan();
        let aspect = width as f32 / height as f32;
        let (near, far) = (0.01f32, 100.0f32);
        let proj = [f / aspect, 0.0, 0.0, 0.0, 0.0, f, 0.0, 0.0, 0.0, 0.0, near / (far - near), far * near / (far - near), 0.0, 0.0, -1.0, 0.0];
        Camera { eye, axes: [x, y, z], f, width, height, view_proj: mul(&proj, &view) }
    }

    /// The camera-space direction through a texel's centre (z -1), rows top-down
    pub fn local(&self, x: u32, y: u32) -> [f32; 3] {
        let aspect = self.width as f32 / self.height as f32;
        let ndc = [(x as f32 + 0.5) / self.width as f32 * 2.0 - 1.0, 1.0 - (y as f32 + 0.5) / self.height as f32 * 2.0];
        [ndc[0] * aspect / self.f, ndc[1] / self.f, -1.0]
    }

    /// The world direction through a texel's centre
    pub fn ray(&self, x: u32, y: u32) -> [f32; 3] {
        let c = self.local(x, y);
        normalized([0, 1, 2].map(|k| self.axes[0][k] * c[0] + self.axes[1][k] * c[1] + self.axes[2][k] * c[2]))
    }

    /// A texel's cross-section at distance t along its ray (m^2): t^2 times its solid angle
    pub fn texel_area(&self, x: u32, y: u32, t: f32) -> f32 {
        let c = self.local(x, y);
        let cos = 1.0 / dot(c, c).sqrt();
        let side = 2.0 / (self.f * self.height as f32); // a texel's size on the plane 1 m away
        t * t * side * side * cos * cos * cos
    }
}

/// One frame through the C ABI as the bridge drives it, the floor in its tables
#[allow(clippy::too_many_arguments)]
pub unsafe fn frame(warp: &mut Warp, heap: &BridgeHeap, owners: &[LqRecordOwner], records: u64, tlas: u64, f: i32, emitters: &[f32], cam: &Camera) {
    frame_boxes(warp, heap, owners, records, tlas, f, emitters, &[], cam);
}

/// frame, with the characters' boxes (6 floats each: min, max) as the bridge commits them
#[allow(clippy::too_many_arguments)]
/// LIQUID_FPS: the frame rate the checks that draw with frame_boxes run at (60; the game runs at 20 - 30 with the bridge)
pub fn test_fps() -> f64 {
    std::env::var("LIQUID_FPS").ok().and_then(|v| v.parse().ok()).filter(|&v: &f64| v >= 10.0 && v <= 240.0).unwrap_or(60.0)
}

pub unsafe fn frame_boxes(
    warp: &mut Warp,
    heap: &BridgeHeap,
    owners: &[LqRecordOwner],
    records: u64,
    tlas: u64,
    f: i32,
    emitters: &[f32],
    boxes: &[f32],
    cam: &Camera,
) {
    let n = (emitters.len() / 16) as i32;
    let m = (boxes.len() / 6) as i32;
    assert_eq!(lq_commit(f, f64::from(f) / test_fps(), n, emitters.as_ptr(), m, if m > 0 { boxes.as_ptr() } else { std::ptr::null() }), LQ_OK);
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
        depth_readable: i32::from(SCENE_DEPTH.load(Ordering::Relaxed)),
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

/// A liquid's optics for the previews: name, absorption sigma_a and reduced scattering sigma_s' (per mm, rgb), index
pub type Optics = (&'static str, [f32; 3], [f32; 3], f32);
pub const WATER: Optics = ("water", [0.00034, 0.000057, 0.0000092], [0.0, 0.0, 0.0], 1.333);
pub const MILK: Optics = ("milk", [0.0011, 0.0024, 0.014], [2.55, 3.21, 3.77], 1.35);
pub const SYRUP: Optics = ("syrup", [0.01, 0.05, 0.3], [0.0, 0.0, 0.0], 1.49);

/// What lies behind the liquid along a ray: a 5 mm checker on the floor y = 0 (lit from above, irradiance 1, and by the sky,
/// 0.25), grey sky elsewhere
pub fn floor_behind(eye: [f32; 3]) -> impl Fn([f32; 3]) -> f32 {
    move |d: [f32; 3]| {
        if d[1] >= -1e-4 {
            return 0.5;
        }
        let s = -eye[1] / d[1];
        let (x, z) = (eye[0] + d[0] * s, eye[2] + d[2] * s);
        let check = ((x / 0.005).floor() as i64 + (z / 0.005).floor() as i64).rem_euclid(2);
        (if check == 0 { 0.25 } else { 0.55 }) * 1.25
    }
}

/// LIQUID_IMAGES: what the liquid's surface looked like, as PNGs at its size: its thickness, its normals, and a shaded
/// preview per liquid (as the Unity composite will do it, simplified: one light, a grey sky, what `behind` says lies
/// behind; Kubelka-Munk for the body, Fresnel and a GGX highlight)
#[allow(clippy::too_many_arguments)]
pub fn write_images(
    dir: &std::path::Path,
    view: &str,
    cam: &Camera,
    a: &[[f32; 4]],
    b: &[[u8; 4]],
    behind: &dyn Fn([f32; 3]) -> f32,
    light: [f32; 3],
    liquids: &[Optics],
) {
    std::fs::create_dir_all(dir).unwrap();
    let (w, h) = (cam.width, cam.height);
    let oct = |e: [f32; 2]| {
        let mut n = [e[0], e[1], 1.0 - e[0].abs() - e[1].abs()];
        if n[2] < 0.0 {
            let (x, y) = (n[0], n[1]);
            n[0] = (1.0 - y.abs()) * if x >= 0.0 { 1.0 } else { -1.0 };
            n[1] = (1.0 - x.abs()) * if y >= 0.0 { 1.0 } else { -1.0 };
        }
        normalized(n)
    };
    let srgb = |c: f32| ((c / (1.0 + 0.25 * c)).max(0.0).powf(1.0 / 2.2).min(1.0) * 255.0) as u8;
    let thickest = a.iter().zip(b).filter(|(_, b)| b[3] & 1 != 0).map(|(a, _)| a[3]).fold(0.0f32, f32::max).max(1e-3);
    let light = normalized(light);
    let mut images: Vec<(String, Vec<u8>)> = vec![
        (format!("{view}_thickness.png"), vec![0u8; (w * h * 3) as usize]),
        (format!("{view}_normals.png"), vec![0u8; (w * h * 3) as usize]),
    ];
    for (name, ..) in liquids {
        images.push((format!("{view}_preview_{name}.png"), vec![0u8; (w * h * 3) as usize]));
    }
    for y in 0..h {
        for x in 0..w {
            let at = (y * w + x) as usize;
            let d = cam.ray(x, y);
            let bg = behind(d);
            let covered = b[at][3] & 1 != 0;
            let n = oct([a[at][0], a[at][1]]);
            let thickness = a[at][3];
            let mut pixels: Vec<[u8; 3]> = Vec::new();
            if covered {
                let q = (thickness / thickest).clamp(0.0, 1.0);
                pixels.push([(q * 255.0) as u8, (q.sqrt() * 230.0) as u8, (255.0 * (1.0 - q * 0.6)) as u8]);
                pixels.push(n.map(|v| ((v * 0.5 + 0.5) * 255.0) as u8));
            } else {
                let g = srgb(bg);
                pixels.push([0, 0, 0]);
                pixels.push([g / 3, g / 3, g / 3]);
            }
            let v = d.map(|c| -c);
            let reach = if b[at][0] & 15 == 15 { 1.0 } else { 0.0 };
            for (_, absorption, scattering, ior) in liquids {
                if !covered {
                    let g = srgb(bg);
                    pixels.push([g, g, g]);
                    continue;
                }
                let nv = dot(n, v).clamp(1e-3, 1.0);
                let f0 = ((ior - 1.0) / (ior + 1.0)).powi(2);
                let fresnel = f0 + (1.0 - f0) * (1.0 - nv).powi(5);
                let nl = dot(n, light).max(0.0);
                let half = normalized([light[0] + v[0], light[1] + v[1], light[2] + v[2]]);
                let alpha2 = 0.05f32 * 0.05;
                let nh = dot(n, half).max(0.0);
                let ggx = alpha2 / (std::f32::consts::PI * (nh * nh * (alpha2 - 1.0) + 1.0).powi(2));
                let specular = (ggx * fresnel / (4.0 * nv.max(0.05))).min(30.0) * nl * reach;
                let irradiance = nl * reach + 0.25;
                let mut c = [0.0f32; 3];
                for k in 0..3 {
                    let (sa, ss) = (absorption[k], scattering[k]);
                    let kk = 2.0 * sa;
                    let (r, t) = if ss < 1e-4 {
                        (0.0, (-kk * thickness).exp())
                    } else {
                        let aa = 1.0 + kk / ss;
                        let bb = (aa * aa - 1.0).max(0.0).sqrt();
                        let xx = bb * ss * thickness;
                        let den = aa * xx.sinh() + bb * xx.cosh();
                        (xx.sinh() / den, bb / den)
                    };
                    let direct = (-(sa + ss) * thickness).exp();
                    let body = direct * bg + r * irradiance + (t - direct).max(0.0) * bg;
                    c[k] = fresnel * 0.5 + specular + (1.0 - fresnel) * body;
                }
                pixels.push(c.map(srgb));
            }
            for (img, px) in images.iter_mut().zip(&pixels) {
                img.1[at * 3..at * 3 + 3].copy_from_slice(px);
            }
        }
    }
    for (name, data) in &images {
        write_png(&dir.join(name), w, h, data);
    }
    println!("[images] {} ({w} x {h}) in {}", images.iter().map(|(n, _)| n.as_str()).collect::<Vec<_>>().join(", "), dir.display());
}



/// LIQUID_IMAGES: the films in a rectangle of the wetness atlas (clear + turbid, micrometres), on a log scale from 1 um
/// (dark blue) through 30 (cyan) and 300 (yellow) to 1000 (white), black where dry; `scale` texels a side per atlas texel
pub fn write_films(path: &std::path::Path, texels: &[[f32; 2]], atlas: u32, rect: (u32, u32, u32, u32), scale: u32) {
    let (x0, y0, w, h) = rect;
    let (sw, sh) = (w * scale, h * scale);
    let mut rgb = vec![0u8; (sw * sh * 3) as usize];
    for y in 0..h {
        for x in 0..w {
            let film = texels[((y0 + y) * atlas + x0 + x) as usize];
            let um = film[0] + film[1];
            let px: [u8; 3] = if um < 1.0 {
                [0, 0, 0]
            } else {
                let q = (um.log10() / 3.0).clamp(0.0, 1.0); // 1 um .. 1 mm
                let ramp = |a: f32, b: f32, c: f32, d: f32| -> f32 {
                    if q < 0.33 {
                        a + (b - a) * q / 0.33
                    } else if q < 0.66 {
                        b + (c - b) * (q - 0.33) / 0.33
                    } else {
                        c + (d - c) * (q - 0.66) / 0.34
                    }
                };
                [ramp(0.05, 0.0, 1.0, 1.0), ramp(0.05, 0.85, 0.9, 1.0), ramp(0.5, 1.0, 0.1, 1.0)].map(|v| (v.clamp(0.0, 1.0) * 255.0) as u8)
            };
            for dy in 0..scale {
                for dx in 0..scale {
                    let o = (((y * scale + dy) * sw + x * scale + dx) * 3) as usize;
                    rgb[o..o + 3].copy_from_slice(&px);
                }
            }
        }
    }
    write_png(path, sw, sh, &rgb);
}
