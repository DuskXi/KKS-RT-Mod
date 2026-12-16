// ---- 2026-11-18 (WP9 9E item 4: the card textures' final BC7 blocks by content): a texture read back on Unity's render thread.
//
// The bridge makes each card texture's BC7 copy on the GPU; to keep those blocks the host needs their bytes. Unity's
// AsyncGPUReadback does not take compressed formats, and the immediate context may only be used on Unity's render thread, so:
//   kksr_loader_readback_begin(texture) -> id      the main thread asks (the texture's native pointer: a texture or a view)
//   kksr_loader_render_event()                      the function GL.IssuePluginEvent(func, id) runs on the render thread:
//                                                   a staging copy (CopyResource), every subresource mapped and copied out
//   kksr_loader_readback_take(id, out, len) -> n    the main thread takes the bytes (mips one after another, rows packed as
//                                                   the blocks of the format); 0 while not done, -1 failed, -2 too small
// (included into lib.rs: the same module, its vtable / release / layout / Texture2DDesc)

use std::collections::HashMap;
use std::sync::Mutex;

struct Readback {
    texture: usize,
    state: i32, // 0 waiting, 1 done, -1 failed
    bytes: Vec<u8>,
}

static READBACKS: Mutex<Option<HashMap<i32, Readback>>> = Mutex::new(None);
static NEXT_ID: AtomicUsize = AtomicUsize::new(1);

#[repr(C)]
struct MappedSubresource {
    data: *mut u8,
    row_pitch: u32,
    depth_pitch: u32,
}

// IID_ID3D11Texture2D {6f15aaf2-d208-4e89-9ab4-489535d34f9c}
const IID_TEXTURE2D: [u8; 16] = [0xf2, 0xaa, 0x15, 0x6f, 0x08, 0xd2, 0x89, 0x4e, 0x9a, 0xb4, 0x48, 0x95, 0x35, 0xd3, 0x4f, 0x9c];

unsafe fn as_texture(pointer: *mut c_void) -> *mut c_void {
    // a texture answers QueryInterface(ID3D11Texture2D); a view gives its resource (ID3D11View::GetResource, 7)
    let query: extern "system" fn(*mut c_void, *const u8, *mut *mut c_void) -> HResult = std::mem::transmute(*vtable(pointer).add(0));
    let mut tex = std::ptr::null_mut();
    if query(pointer, IID_TEXTURE2D.as_ptr(), &mut tex) >= 0 && !tex.is_null() {
        return tex;
    }
    let get_resource: extern "system" fn(*mut c_void, *mut *mut c_void) = std::mem::transmute(*vtable(pointer).add(7));
    let mut res = std::ptr::null_mut();
    get_resource(pointer, &mut res);
    if res.is_null() {
        return std::ptr::null_mut();
    }
    let query2: extern "system" fn(*mut c_void, *const u8, *mut *mut c_void) -> HResult = std::mem::transmute(*vtable(res).add(0));
    let mut tex2 = std::ptr::null_mut();
    let ok = query2(res, IID_TEXTURE2D.as_ptr(), &mut tex2) >= 0;
    release(res);
    if ok { tex2 } else { std::ptr::null_mut() }
}

unsafe fn read_now(pointer: *mut c_void) -> Option<Vec<u8>> {
    let tex = as_texture(pointer);
    if tex.is_null() {
        return None;
    }
    let mut out = None;
    // ID3D11Texture2D::GetDesc (10); ID3D11DeviceChild::GetDevice (3); ID3D11Device::GetImmediateContext (40)
    let get_desc: extern "system" fn(*mut c_void, *mut Texture2DDesc) = std::mem::transmute(*vtable(tex).add(10));
    let mut desc: Texture2DDesc = std::mem::zeroed();
    get_desc(tex, &mut desc);
    let get_device: extern "system" fn(*mut c_void, *mut *mut c_void) = std::mem::transmute(*vtable(tex).add(3));
    let mut device = std::ptr::null_mut();
    get_device(tex, &mut device);
    if !device.is_null() {
        let get_context: extern "system" fn(*mut c_void, *mut *mut c_void) = std::mem::transmute(*vtable(device).add(40));
        let mut context = std::ptr::null_mut();
        get_context(device, &mut context);
        let staging_desc = Texture2DDesc {
            width: desc.width, height: desc.height, mip_levels: desc.mip_levels, array_size: 1, format: desc.format,
            sample_count: 1, sample_quality: 0, usage: 3, bind_flags: 0, cpu_access_flags: 0x20000, misc_flags: 0,
        };
        let create: extern "system" fn(*mut c_void, *const Texture2DDesc, *const c_void, *mut *mut c_void) -> HResult =
            std::mem::transmute(*vtable(device).add(5));
        let mut staging = std::ptr::null_mut();
        if !context.is_null() && create(device, &staging_desc, std::ptr::null(), &mut staging) >= 0 && !staging.is_null() {
            // ID3D11DeviceContext::CopyResource (47), Map (14), Unmap (15)
            let copy: extern "system" fn(*mut c_void, *mut c_void, *mut c_void) = std::mem::transmute(*vtable(context).add(47));
            let map: extern "system" fn(*mut c_void, *mut c_void, u32, u32, u32, *mut MappedSubresource) -> HResult =
                std::mem::transmute(*vtable(context).add(14));
            let unmap: extern "system" fn(*mut c_void, *mut c_void, u32) = std::mem::transmute(*vtable(context).add(15));
            copy(context, staging, tex);
            if let Some((block, bytes)) = layout(desc.format) {
                let mut data = Vec::new();
                let mut ok = true;
                for m in 0..desc.mip_levels {
                    let w = (desc.width >> m).max(1);
                    let h = (desc.height >> m).max(1);
                    let rows = (h + block - 1) / block;
                    let row = (((w + block - 1) / block) * bytes) as usize;
                    let mut mapped: MappedSubresource = std::mem::zeroed();
                    if map(context, staging, m, 1, 0, &mut mapped) < 0 || mapped.data.is_null() {
                        ok = false;
                        break;
                    }
                    for r in 0..rows {
                        let src = std::slice::from_raw_parts(mapped.data.add((r * mapped.row_pitch) as usize), row);
                        data.extend_from_slice(src);
                    }
                    unmap(context, staging, m);
                }
                if ok {
                    out = Some(data);
                }
            }
            release(staging);
        }
        if !context.is_null() {
            release(context);
        }
        release(device);
    }
    release(tex);
    out
}

#[no_mangle]
pub unsafe extern "C" fn kksr_loader_readback_begin(texture: *mut c_void) -> i32 {
    if texture.is_null() {
        return 0;
    }
    let id = NEXT_ID.fetch_add(1, Ordering::Relaxed) as i32;
    let mut all = READBACKS.lock().unwrap();
    all.get_or_insert_with(HashMap::new).insert(id, Readback { texture: texture as usize, state: 0, bytes: Vec::new() });
    id
}

// ---- the BC7 card textures made again from their kept blocks: exactly as the bridge's encoder makes its target (native
// TexCompress.h Begin: a BC7_TYPELESS texture, usage default, shader resource; the view BC7_UNORM_SRGB or BC7_UNORM, every mip)
//   kksr_loader_create_bc7(device, width, height, mips, data, length, srgb, out_view) -> HRESULT
//   kksr_loader_release_later(view) -> id     GL.IssuePluginEvent(kksr_loader_render_event(), id) lets it go on the render
//                                             thread, after every draw queued before (the texture's Unity object destroyed)

static RELEASES: Mutex<Option<HashMap<i32, usize>>> = Mutex::new(None);

#[no_mangle]
pub unsafe extern "C" fn kksr_loader_create_bc7(device: *mut c_void, width: u32, height: u32, mips: u32, data: *const u8, length: usize, srgb: i32,
                                                out_view: *mut *mut c_void) -> i32 {
    if device.is_null() || data.is_null() || out_view.is_null() {
        return E_INVALIDARG;
    }
    *out_view = std::ptr::null_mut();
    let job = Job { width, height, mips, dxgi_format: 97, data, length };
    let subs = match subresources(&job) {
        Some(s) => s,
        None => return E_INVALIDARG,
    };
    let desc = Texture2DDesc {
        width, height, mip_levels: mips, array_size: 1, format: 97, sample_count: 1, sample_quality: 0,
        usage: 0, bind_flags: BIND_SHADER_RESOURCE, cpu_access_flags: 0, misc_flags: 0,
    };
    let create_texture: extern "system" fn(*mut c_void, *const Texture2DDesc, *const SubresourceData, *mut *mut c_void) -> HResult =
        std::mem::transmute(*vtable(device).add(5));
    let create_view: extern "system" fn(*mut c_void, *mut c_void, *const ViewDesc, *mut *mut c_void) -> HResult =
        std::mem::transmute(*vtable(device).add(7));
    let mut texture = std::ptr::null_mut();
    let hr = create_texture(device, &desc, subs.as_ptr(), &mut texture);
    if hr < 0 {
        return hr;
    }
    // D3D11_SHADER_RESOURCE_VIEW_DESC: format, D3D11_SRV_DIMENSION_TEXTURE2D (4), {most detailed mip 0, mip levels -1}
    let view_desc = ViewDesc { format: if srgb != 0 { 99 } else { 98 }, dimension: 4, most_detailed_mip: 0, mip_levels: u32::MAX, pad: [0; 2] };
    let mut view = std::ptr::null_mut();
    let hr = create_view(device, texture, &view_desc, &mut view);
    release(texture); // the view holds it
    if hr < 0 {
        return hr;
    }
    *out_view = view;
    0
}

#[repr(C)]
struct ViewDesc {
    format: u32,
    dimension: u32,
    most_detailed_mip: u32,
    mip_levels: u32,
    pad: [u32; 2], // the union is 16 bytes (the largest member)
}

#[no_mangle]
pub unsafe extern "C" fn kksr_loader_release_later(object: *mut c_void) -> i32 {
    if object.is_null() {
        return 0;
    }
    let id = NEXT_ID.fetch_add(1, Ordering::Relaxed) as i32;
    RELEASES.lock().unwrap().get_or_insert_with(HashMap::new).insert(id, object as usize);
    id
}

extern "system" fn render_event(id: i32) {
    let let_go = RELEASES.lock().unwrap().as_mut().and_then(|m| m.remove(&id));
    if let Some(object) = let_go {
        unsafe { release(object as *mut c_void) };
        return;
    }
    let texture = {
        let all = READBACKS.lock().unwrap();
        match all.as_ref().and_then(|m| m.get(&id)) {
            Some(r) if r.state == 0 => r.texture,
            _ => return,
        }
    };
    let result = unsafe { read_now(texture as *mut c_void) };
    let mut all = READBACKS.lock().unwrap();
    if let Some(r) = all.as_mut().and_then(|m| m.get_mut(&id)) {
        match result {
            Some(bytes) => {
                r.bytes = bytes;
                r.state = 1;
            }
            None => r.state = -1,
        }
    }
}

#[no_mangle]
pub extern "C" fn kksr_loader_render_event() -> *const c_void {
    render_event as *const c_void
}

#[no_mangle]
pub unsafe extern "C" fn kksr_loader_readback_take(id: i32, out: *mut u8, len: usize) -> i64 {
    let mut all = READBACKS.lock().unwrap();
    let map = match all.as_mut() {
        Some(m) => m,
        None => return -1,
    };
    let state = match map.get(&id) {
        Some(r) => r.state,
        None => return -1,
    };
    if state == 0 {
        return 0;
    }
    if state < 0 {
        map.remove(&id);
        return -1;
    }
    let n = map.get(&id).map(|r| r.bytes.len()).unwrap_or(0);
    if out.is_null() {
        return n as i64; // the size first; the bytes stay until taken
    }
    if len < n {
        return -2;
    }
    let r = map.remove(&id).unwrap();
    std::ptr::copy_nonoverlapping(r.bytes.as_ptr(), out, n);
    n as i64
}
