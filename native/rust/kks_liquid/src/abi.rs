//! The structs of the C ABI (native/kks_liquid.h: keep in step; the sizes are checked on both sides).

use std::ffi::c_void;

use crate::state::{LogFn, TrackMemoryFn};

/// Where the bridge's shader-visible heap keeps what the liquid reads (RTBridge.cpp's heap slots)
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct LqHeapLayout {
    pub mesh_indices: u32,
    pub mesh_uvs: u32,
    pub mesh_uv1s: u32,
    pub mesh_positions: u32,
    pub mesh_prev_positions: u32,
    pub depth: u32,
    /// the liquid's own slots (HEAP_SLOTS of them): 0 the debug texture's UAV, 1 the wetness atlas' UAV, 2 its SRV (the ray
    /// tracing's hits), 3 the records' wetness rectangles (SRV, the hits), 4 the geometry map, 5 - 7 the surface, 8 the
    /// atlas' liquid types
    pub liquid: u32,
}
const _: () = assert!(std::mem::size_of::<LqHeapLayout>() == 28);

#[repr(C)]
pub struct LqCreateInfo {
    pub struct_size: u32,
    pub descriptor_size: u32,
    pub dev12: *mut c_void, // ID3D12Device5
    pub dev11: *mut c_void, // ID3D11Device5 (Unity's: the textures Unity reads are made on it and opened by D3D12)
    pub queue: *mut c_void, // ID3D12CommandQueue (the timestamps' frequency)
    pub heap: *mut c_void,  // ID3D12DescriptorHeap, shader visible
    pub layout: LqHeapLayout,
    pub reserved: u32,
    pub log: Option<LogFn>,
    pub track_memory: Option<TrackMemoryFn>,
}
const _: () = assert!(std::mem::size_of::<LqCreateInfo>() == 88);

/// Per geometry record of the frame (the bridge fills it next to its records)
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct LqRecordOwner {
    /// the mesh's own vertices (x y z, mesh space; a skinned mesh's rest pose) and triangles, for its area (P1); may be null
    pub vertices: *const f32,
    pub indices: *const u32,
    pub vertex_floats: u32,
    pub index_count: u32,
    pub mesh: i32,     // the mesh's id (Unity renderer instance id)
    pub material: i32, // the submesh's material id
    pub slot: u32,     // its descriptor slot (index / position views); NO_SLOT none
    pub kind: u32,     // the record's Kind
    pub room: i32,
    pub uv1: i32,        // its uv1 (lightmap coordinates, unique) is in the bridge's tables
    pub area_scale: f32, // the transform's area scale
    pub reserved: u32,
}
const _: () = assert!(std::mem::size_of::<LqRecordOwner>() == 56);

impl LqRecordOwner {
    pub fn vertices(&self) -> &[f32] {
        if self.vertices.is_null() {
            return &[];
        }
        // SAFETY: the bridge keeps the mesh's arrays alive for the frame
        unsafe { std::slice::from_raw_parts(self.vertices, self.vertex_floats as usize) }
    }

    pub fn indices(&self) -> &[u32] {
        if self.indices.is_null() {
            return &[];
        }
        // SAFETY: as vertices
        unsafe { std::slice::from_raw_parts(self.indices, self.index_count as usize) }
    }
}

#[repr(C)]
pub struct LqFrame {
    pub list: *mut c_void, // ID3D12GraphicsCommandList4, open
    pub heap: *mut c_void, // ID3D12DescriptorHeap (the one given at create)
    pub owners: *const LqRecordOwner,
    pub tlas: u64,    // GPU virtual address of the frame's top level
    pub records: u64, // GPU virtual address of the geometry records
    pub owner_count: u32,
    pub record_count: u32,
    pub slot: u32, // the bridge's frame slot: its upload buffers are reused only after that slot's fence
    pub frame: i32,
    pub camera: i32, // a camera frame with its snapshot (the liquid runs only then)
    pub depth_readable: i32,
    pub depth_width: u32,
    pub depth_height: u32,
    pub bottom_up: i32,
    pub view_proj_valid: i32,
    pub camera_pos: [f32; 3],
    pub view_proj: [f32; 16],
    pub inv_gpu_view_proj: [f32; 16],
}
const _: () = assert!(std::mem::size_of::<LqFrame>() == 224);

impl LqFrame {
    pub fn owners(&self) -> &[LqRecordOwner] {
        if self.owners.is_null() {
            return &[];
        }
        // SAFETY: the bridge keeps them for the call
        unsafe { std::slice::from_raw_parts(self.owners, self.owner_count as usize) }
    }
}
