//! KKSR parallel loader (WP9 9E; trial T7 of docs/standalone/控制反转规划.md 8.2): textures made on worker threads.
//!
//! Unity (D3D11) creates a texture's GPU copy on its render thread when a script calls Apply / LoadRawTextureData, one at a
//! time. D3D11's device creation methods are thread-safe unless the device was made with D3D11_CREATE_DEVICE_SINGLETHREADED
//! (only the immediate context is not): so the textures can be made, with their data, on as many threads as we like, and
//! handed to Unity with Texture2D.CreateExternalTexture (which, on D3D11, takes an ID3D11ShaderResourceView*), no copy.
//!
//! Only the standard library: the few COM calls are made through their vtables by hand (index = the method's place in the
//! interface as d3d11.h declares it, IUnknown's three first). C ABI for the host plugin (KKSR.Host, Trials/LoaderTrial.cs).
//!
//!   kksr_loader_device_from(texture)          Unity's device, from any of its textures' native pointer (AddRef'd)
//!   kksr_loader_creation_flags(device)        the device's creation flags (0x1 SINGLETHREADED: worker creation not allowed)
//!   kksr_loader_create(device, jobs, n, threads, out_views, out_hr)  each job's texture and view, on `threads` threads
//!   kksr_loader_release(object)               IUnknown::Release

use std::ffi::c_void;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::thread;

type HResult = i32;

#[repr(C)]
struct Texture2DDesc {
    width: u32,
    height: u32,
    mip_levels: u32,
    array_size: u32,
    format: u32,
    sample_count: u32,
    sample_quality: u32,
    usage: u32,
    bind_flags: u32,
    cpu_access_flags: u32,
    misc_flags: u32,
}

#[repr(C)]
struct SubresourceData {
    sys_mem: *const c_void,
    pitch: u32,
    slice_pitch: u32,
}

/// One texture to make: Unity's raw layout (GetRawTextureData: the mip chain one after another, rows tightly packed).
#[repr(C)]
pub struct Job {
    pub width: u32,
    pub height: u32,
    pub mips: u32,
    pub dxgi_format: u32,
    pub data: *const u8,
    pub length: usize,
}

const USAGE_IMMUTABLE: u32 = 1;
const BIND_SHADER_RESOURCE: u32 = 0x8;
const E_INVALIDARG: HResult = 0x8007_0057u32 as i32;

unsafe fn vtable(object: *mut c_void) -> *const usize {
    *(object as *const *const usize)
}

unsafe fn release(object: *mut c_void) -> u32 {
    let f: extern "system" fn(*mut c_void) -> u32 = std::mem::transmute(*vtable(object).add(2));
    f(object)
}

/// (block width in pixels, bytes per block) of the formats Unity's textures come in here; None: not handled
fn layout(format: u32) -> Option<(u32, u32)> {
    match format {
        28 | 29 | 87 | 88 | 91 => Some((1, 4)),  // R8G8B8A8_UNORM(_SRGB), B8G8R8A8_UNORM, B8G8R8X8, B8G8R8A8_UNORM_SRGB
        61 => Some((1, 1)),                       // R8_UNORM
        10 => Some((1, 8)),                       // R16G16B16A16_FLOAT
        71 | 72 | 80 | 81 => Some((4, 8)),        // BC1, BC4
        74 | 75 | 77 | 78 | 83 | 84 | 97 | 98 | 99 => Some((4, 16)), // BC2, BC3, BC5, BC7 (97 typeless: the bridge's BC7 targets)
        _ => None,
    }
}

/// the per-mip pitches of a job, or None when its data is too short
fn subresources(job: &Job) -> Option<Vec<SubresourceData>> {
    let (block, bytes) = layout(job.dxgi_format)?;
    let mut out = Vec::with_capacity(job.mips as usize);
    let mut offset = 0usize;
    for m in 0..job.mips {
        let w = (job.width >> m).max(1);
        let h = (job.height >> m).max(1);
        let bw = (w + block - 1) / block;
        let bh = (h + block - 1) / block;
        let pitch = bw * bytes;
        let size = (pitch * bh) as usize;
        if offset + size > job.length {
            return None;
        }
        out.push(SubresourceData { sys_mem: unsafe { job.data.add(offset) } as *const c_void, pitch, slice_pitch: size as u32 });
        offset += size;
    }
    Some(out)
}

unsafe fn make_one(device: *mut c_void, job: &Job) -> (*mut c_void, HResult) {
    let subs = match subresources(job) {
        Some(s) => s,
        None => return (std::ptr::null_mut(), E_INVALIDARG),
    };
    let desc = Texture2DDesc {
        width: job.width,
        height: job.height,
        mip_levels: job.mips,
        array_size: 1,
        format: job.dxgi_format,
        sample_count: 1,
        sample_quality: 0,
        usage: USAGE_IMMUTABLE,
        bind_flags: BIND_SHADER_RESOURCE,
        cpu_access_flags: 0,
        misc_flags: 0,
    };
    // ID3D11Device::CreateTexture2D (5), CreateShaderResourceView (7)
    let create_texture: extern "system" fn(*mut c_void, *const Texture2DDesc, *const SubresourceData, *mut *mut c_void) -> HResult =
        std::mem::transmute(*vtable(device).add(5));
    let create_view: extern "system" fn(*mut c_void, *mut c_void, *const c_void, *mut *mut c_void) -> HResult =
        std::mem::transmute(*vtable(device).add(7));
    let mut texture = std::ptr::null_mut();
    let hr = create_texture(device, &desc, subs.as_ptr(), &mut texture);
    if hr < 0 {
        return (std::ptr::null_mut(), hr);
    }
    let mut view = std::ptr::null_mut();
    let hr = create_view(device, texture, std::ptr::null(), &mut view);
    release(texture); // the view holds the texture
    if hr < 0 {
        return (std::ptr::null_mut(), hr);
    }
    (view, 0)
}

/// Unity's device from one of its textures (Texture.GetNativeTexturePtr: an ID3D11Resource*), AddRef'd; null when it fails
#[no_mangle]
pub unsafe extern "C" fn kksr_loader_device_from(texture: *mut c_void) -> *mut c_void {
    if texture.is_null() {
        return std::ptr::null_mut();
    }
    // ID3D11DeviceChild::GetDevice (3)
    let get_device: extern "system" fn(*mut c_void, *mut *mut c_void) = std::mem::transmute(*vtable(texture).add(3));
    let mut device = std::ptr::null_mut();
    get_device(texture, &mut device);
    device
}

/// ID3D11Device::GetCreationFlags (38); -1 for no device
#[no_mangle]
pub unsafe extern "C" fn kksr_loader_creation_flags(device: *mut c_void) -> i32 {
    if device.is_null() {
        return -1;
    }
    let f: extern "system" fn(*mut c_void) -> u32 = std::mem::transmute(*vtable(device).add(38));
    f(device) as i32
}

/// Makes each job's texture and its shader resource view on `threads` threads (at least 1); out_views[i] the view (null on a
/// failure), out_hr[i] its HRESULT. Returns how many were made.
#[no_mangle]
pub unsafe extern "C" fn kksr_loader_create(device: *mut c_void, jobs: *const Job, count: i32, threads: i32, out_views: *mut *mut c_void,
                                            out_hr: *mut i32) -> i32 {
    if device.is_null() || jobs.is_null() || count <= 0 || out_views.is_null() || out_hr.is_null() {
        return 0;
    }
    let n = count as usize;
    // raw pointers are not Send: carried as addresses
    let (dev, all, views, hrs) = (device as usize, jobs as usize, out_views as usize, out_hr as usize);
    let next = AtomicUsize::new(0);
    let made = AtomicUsize::new(0);
    let workers = (threads.max(1) as usize).min(n);
    thread::scope(|scope| {
        for _ in 0..workers {
            scope.spawn(|| loop {
                let i = next.fetch_add(1, Ordering::Relaxed);
                if i >= n {
                    break;
                }
                let (view, hr) = make_one(dev as *mut c_void, &*(all as *const Job).add(i));
                *(views as *mut *mut c_void).add(i) = view;
                *(hrs as *mut i32).add(i) = hr;
                if !view.is_null() {
                    made.fetch_add(1, Ordering::Relaxed);
                }
            });
        }
    });
    made.load(Ordering::Relaxed) as i32
}

#[no_mangle]
pub unsafe extern "C" fn kksr_loader_release(object: *mut c_void) -> u32 {
    if object.is_null() {
        return 0;
    }
    release(object)
}

include!("readback.rs");
