//! What the GPU checks share: Direct3D 12 and 11 on WARP (software, on the CPU: the graphics card is never touched) or the
//! adapter LIQUID_ADAPTER names, with the debug layer, a heap laid out like the bridge's, acceleration structures, a mesh in the bridge's tables, the log
//! and the memory ledger the liquid reports to.
#![allow(dead_code)]

use std::ffi::{c_char, c_void, CStr};
use std::mem::ManuallyDrop;
use std::sync::atomic::{AtomicI64, Ordering};
use std::sync::Mutex;

use kks_liquid::abi::{LqCreateInfo, LqHeapLayout, LqRecordOwner};
use kks_liquid::gpu::{LEDGER_LIQUID, LEDGER_SYSTEM};
use windows::core::{Interface, PCWSTR};
use windows::Win32::Foundation::{CloseHandle, HMODULE};
use windows::Win32::Graphics::Direct3D::*;
use windows::Win32::Graphics::Direct3D11::*;
use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;
use windows::Win32::Graphics::Dxgi::*;
use windows::Win32::System::Threading::{CreateEventW, WaitForSingleObject, INFINITE};

pub static LOG: Mutex<Vec<String>> = Mutex::new(Vec::new());
pub static LEDGER: [AtomicI64; 2] = [AtomicI64::new(0), AtomicI64::new(0)];
pub static GBV_ERRORS: AtomicI64 = AtomicI64::new(0);

// LIQUID_VEH=1: CPU exceptions printed as they are raised (first chance), before anything handles them. WARP runs the
// shaders on the CPU and swallows a fault in one, losing the device later; this shows the fault (its code, where, the
// address touched)
#[repr(C)]
struct ExceptionRecord {
    code: u32,
    flags: u32,
    record: *mut ExceptionRecord,
    address: *mut c_void,
    count: u32,
    info: [usize; 15],
}
#[repr(C)]
struct ExceptionPointers {
    record: *mut ExceptionRecord,
    context: *mut c_void,
}
#[link(name = "kernel32")]
extern "system" {
    fn AddVectoredExceptionHandler(first: u32, handler: unsafe extern "system" fn(*mut ExceptionPointers) -> i32) -> *mut c_void;
    fn GetModuleHandleExW(flags: u32, name: *const u16, module: *mut *mut c_void) -> i32;
    fn GetModuleFileNameW(module: *mut c_void, name: *mut u16, size: u32) -> u32;
}
static EXCEPTIONS: AtomicI64 = AtomicI64::new(0);

unsafe extern "system" fn print_exception(pointers: *mut ExceptionPointers) -> i32 {
    let r = unsafe { &*(*pointers).record };
    // errors only (severity 3): not the debug output the debug layer raises for each message, nor C++ exceptions
    if r.code & 0xC000_0000 != 0xC000_0000 || EXCEPTIONS.fetch_add(1, Ordering::Relaxed) >= 20 {
        return 0; // EXCEPTION_CONTINUE_SEARCH
    }
    let mut module = std::ptr::null_mut();
    let mut name = [0u16; 260];
    // GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | UNCHANGED_REFCOUNT
    let where_ = if unsafe { GetModuleHandleExW(6, r.address as *const u16, &mut module) } != 0 {
        let n = unsafe { GetModuleFileNameW(module, name.as_mut_ptr(), 260) } as usize;
        format!("{}+0x{:x}", String::from_utf16_lossy(&name[..n]), r.address as usize - module as usize)
    } else {
        format!("0x{:x} (no module: generated code)", r.address as usize)
    };
    let n = (r.count as usize).min(15);
    eprintln!(
        "[exception] 0x{:08X} at {where_}, thread {:?}, parameters {:x?}",
        r.code,
        std::thread::current().id(),
        &r.info[..n]
    );
    0
}

pub extern "C" fn log_line(line: *const c_char) {
    let text = unsafe { CStr::from_ptr(line) }.to_string_lossy().into_owned();
    println!("[log] {text}");
    LOG.lock().unwrap().push(text);
}

pub extern "C" fn track(category: i32, delta: i64) {
    let i = if category == LEDGER_SYSTEM { 1 } else { 0 };
    assert!(category == LEDGER_LIQUID || category == LEDGER_SYSTEM);
    LEDGER[i].fetch_add(delta, Ordering::Relaxed);
}

pub fn buffer(dev: &ID3D12Device5, bytes: u64, heap: D3D12_HEAP_TYPE, state: D3D12_RESOURCE_STATES, uav: bool) -> ID3D12Resource {
    let props = D3D12_HEAP_PROPERTIES { Type: heap, ..Default::default() };
    let desc = D3D12_RESOURCE_DESC {
        Dimension: D3D12_RESOURCE_DIMENSION_BUFFER,
        Width: bytes.max(256),
        Height: 1,
        DepthOrArraySize: 1,
        MipLevels: 1,
        SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
        Layout: D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
        Flags: if uav { D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS } else { D3D12_RESOURCE_FLAG_NONE },
        ..Default::default()
    };
    let mut r: Option<ID3D12Resource> = None;
    unsafe { dev.CreateCommittedResource(&props, D3D12_HEAP_FLAG_NONE, &desc, state, None, &mut r) }.unwrap();
    r.unwrap()
}

pub fn upload(dev: &ID3D12Device5, bytes: &[u8]) -> ID3D12Resource {
    let r = buffer(dev, bytes.len() as u64, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ, false);
    unsafe {
        let mut p: *mut c_void = std::ptr::null_mut();
        r.Map(0, None, Some(&mut p)).unwrap();
        std::ptr::copy_nonoverlapping(bytes.as_ptr(), p.cast::<u8>(), bytes.len());
        r.Unmap(0, None);
    }
    r
}

pub fn as_bytes<T: Copy>(v: &[T]) -> &[u8] {
    unsafe { std::slice::from_raw_parts(v.as_ptr().cast::<u8>(), std::mem::size_of_val(v)) }
}

pub fn uav_barrier() -> D3D12_RESOURCE_BARRIER {
    D3D12_RESOURCE_BARRIER {
        Type: D3D12_RESOURCE_BARRIER_TYPE_UAV,
        Flags: D3D12_RESOURCE_BARRIER_FLAG_NONE,
        Anonymous: D3D12_RESOURCE_BARRIER_0 { UAV: ManuallyDrop::new(D3D12_RESOURCE_UAV_BARRIER { pResource: ManuallyDrop::new(None) }) },
    }
}

/// The devices, a direct queue with one command list (open), the debug layer's messages
pub struct Warp {
    pub dev: ID3D12Device5,
    pub dev11: ID3D11Device5,
    pub context11: ID3D11DeviceContext,
    pub info_queue: ID3D12InfoQueue,
    pub queue: ID3D12CommandQueue,
    pub allocator: ID3D12CommandAllocator,
    pub list: ID3D12GraphicsCommandList4,
    pub fence: ID3D12Fence,
    pub value: u64,
    /// (2026-11-17) the adapter's memory budget query: this process's use of the card's own memory after every run
    pub adapter3: Option<IDXGIAdapter3>,
}

/// (2026-11-17) the most of the card's memory a check may use: 8 GB, LIQUID_VRAM_CAP_GB otherwise (the 4090
/// is shared with training, which leaves a check under 2 GB; a check past the cap stops instead of growing)
pub fn vram_cap() -> u64 {
    let gb = std::env::var("LIQUID_VRAM_CAP_GB").ok().and_then(|v| v.trim().parse::<f64>().ok()).filter(|g| *g > 0.0).unwrap_or(8.0);
    (gb * 1024.0 * 1024.0 * 1024.0) as u64
}

impl Warp {
    pub fn new() -> Warp {
        unsafe {
            if std::env::var("LIQUID_VEH").is_ok_and(|v| v == "1") && EXCEPTIONS.load(Ordering::Relaxed) == 0 {
                AddVectoredExceptionHandler(1, print_exception);
                println!("[debug] CPU exceptions printed");
            }
            let mut debug: Option<ID3D12Debug> = None;
            D3D12GetDebugInterface(&mut debug).expect("the D3D12 debug layer (Graphics Tools)");
            let debug = debug.unwrap();
            debug.EnableDebugLayer();
            // LIQUID_GBV=1: GPU-based validation too (resource states and descriptor use checked while the GPU runs; slow)
            if std::env::var("LIQUID_GBV").is_ok_and(|v| v == "1") {
                if let Ok(d1) = debug.cast::<ID3D12Debug1>() {
                    d1.SetEnableGPUBasedValidation(true);
                    println!("[debug] GPU-based validation on");
                }
            }
            // DRED: when the device is removed, which command it was at and where a page fault was
            let mut dred: Option<ID3D12DeviceRemovedExtendedDataSettings> = None;
            if D3D12GetDebugInterface(&mut dred).is_ok() {
                if let Some(d) = dred {
                    d.SetAutoBreadcrumbsEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
                    d.SetPageFaultEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
                }
            }
            // WARP unless LIQUID_ADAPTER=hardware (the high-performance GPU: only when the graphics card is free to use) or
            // LIQUID_ADAPTER=integrated (the lowest-power one: the integrated GPU while the graphics card is busy)
            let factory: IDXGIFactory6 = CreateDXGIFactory2(DXGI_CREATE_FACTORY_FLAGS(0)).unwrap();
            let preference = match std::env::var("LIQUID_ADAPTER").as_deref() {
                Ok("hardware") => Some(DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE),
                Ok("integrated") => Some(DXGI_GPU_PREFERENCE_MINIMUM_POWER),
                _ => None,
            };
            let adapter: IDXGIAdapter = match preference {
                Some(p) => factory.EnumAdapterByGpuPreference::<IDXGIAdapter1>(0, p).unwrap().cast().unwrap(),
                None => factory.EnumWarpAdapter().unwrap(),
            };
            let desc = adapter.GetDesc().unwrap_or_default();
            let name = String::from_utf16_lossy(&desc.Description[..desc.Description.iter().position(|c| *c == 0).unwrap_or(128)]);
            println!("[adapter] {name}");
            let mut dev: Option<ID3D12Device5> = None;
            D3D12CreateDevice(&adapter, D3D_FEATURE_LEVEL_12_1, &mut dev).unwrap();
            let dev = dev.unwrap();
            // the liquid traces rays from its compute shaders (inline ray tracing: tier 1.1)
            let mut options5 = D3D12_FEATURE_DATA_D3D12_OPTIONS5::default();
            let _ = dev.CheckFeatureSupport(
                D3D12_FEATURE_D3D12_OPTIONS5,
                (&mut options5 as *mut D3D12_FEATURE_DATA_D3D12_OPTIONS5).cast(),
                std::mem::size_of::<D3D12_FEATURE_DATA_D3D12_OPTIONS5>() as u32,
            );
            println!("[adapter] ray tracing tier {}", options5.RaytracingTier.0);
            assert!(options5.RaytracingTier.0 >= D3D12_RAYTRACING_TIER_1_1.0, "{name}: no inline ray tracing (tier 1.1), which the liquid needs");
            let info_queue: ID3D12InfoQueue = dev.cast().unwrap();
            let mut dev11: Option<ID3D11Device> = None;
            let mut context11: Option<ID3D11DeviceContext> = None;
            D3D11CreateDevice(
                Some(&adapter),
                D3D_DRIVER_TYPE_UNKNOWN,
                HMODULE::default(),
                D3D11_CREATE_DEVICE_FLAG(0),
                Some(&[D3D_FEATURE_LEVEL_11_1]),
                D3D11_SDK_VERSION,
                Some(&mut dev11),
                None,
                Some(&mut context11),
            )
            .unwrap();
            let dev11: ID3D11Device5 = dev11.unwrap().cast().unwrap();
            let queue: ID3D12CommandQueue =
                dev.CreateCommandQueue(&D3D12_COMMAND_QUEUE_DESC { Type: D3D12_COMMAND_LIST_TYPE_DIRECT, ..Default::default() }).unwrap();
            let allocator: ID3D12CommandAllocator = dev.CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT).unwrap();
            let list: ID3D12GraphicsCommandList4 =
                dev.CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, &allocator, None::<&ID3D12PipelineState>).unwrap();
            let fence: ID3D12Fence = dev.CreateFence(0, D3D12_FENCE_FLAG_NONE).unwrap();
            let adapter3 = adapter.cast::<IDXGIAdapter3>().ok();
            Warp { dev, dev11, context11: context11.unwrap(), info_queue, queue, allocator, list, fence, value: 0, adapter3 }
        }
    }

    /// Close, run and wait; the list is open again afterwards
    pub fn run(&mut self) {
        unsafe {
            self.list.Close().unwrap();
            self.queue.ExecuteCommandLists(&[Some(self.list.cast::<ID3D12CommandList>().unwrap())]);
            self.value += 1;
            self.queue.Signal(&self.fence, self.value).unwrap();
            if self.fence.GetCompletedValue() < self.value {
                let event = CreateEventW(None, false, false, PCWSTR::null()).unwrap();
                self.fence.SetEventOnCompletion(self.value, event).unwrap();
                WaitForSingleObject(event, INFINITE);
                let _ = CloseHandle(event);
            }
            if let Some(report) = self.removed() {
                panic!("{report}");
            }
            if let Some(a) = &self.adapter3 {
                let mut info = DXGI_QUERY_VIDEO_MEMORY_INFO::default();
                if a.QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &mut info).is_ok() && info.CurrentUsage > vram_cap() {
                    panic!(
                        "this check uses {:.2} GB of the card's memory, over the cap of {:.2} GB (LIQUID_VRAM_CAP_GB): stopped",
                        info.CurrentUsage as f64 / 1073741824.0,
                        vram_cap() as f64 / 1073741824.0
                    );
                }
            }
            self.allocator.Reset().unwrap();
            self.list.Reset(&self.allocator, None::<&ID3D12PipelineState>).unwrap();
        }
    }

    /// None while the device is fine; otherwise what DRED saw: per command list how far it got (the operations round the
    /// last one done) and the page fault's address
    pub fn removed(&self) -> Option<String> {
        unsafe {
            let reason = self.dev.GetDeviceRemovedReason();
            if reason.is_ok() {
                return None;
            }
            let mut out = format!("the device was removed: {reason:?}\n");
            if let Ok(dred) = self.dev.cast::<ID3D12DeviceRemovedExtendedData>() {
                if let Ok(crumbs) = dred.GetAutoBreadcrumbsOutput() {
                    let mut node = crumbs.pHeadAutoBreadcrumbNode;
                    while !node.is_null() {
                        let n = &*node;
                        let last = if n.pLastBreadcrumbValue.is_null() { 0 } else { *n.pLastBreadcrumbValue };
                        out += &format!("  a command list: {last} of {} operations done\n", n.BreadcrumbCount);
                        if last < n.BreadcrumbCount && !n.pCommandHistory.is_null() {
                            for i in last.saturating_sub(8)..(last + 4).min(n.BreadcrumbCount) {
                                let op = *n.pCommandHistory.add(i as usize);
                                out += &format!("    {} {i}: operation {}\n", if i == last { "->" } else { "  " }, op.0);
                            }
                        }
                        node = n.pNext;
                    }
                }
                if let Ok(fault) = dred.GetPageFaultAllocationOutput() {
                    out += &format!("  page fault at 0x{:x}\n", fault.PageFaultVA);
                }
            }
            Some(out)
        }
    }

    /// Every message the debug layer stored (and how many were errors), then cleared
    pub fn debug_messages(&self) -> (Vec<String>, usize) {
        let mut out = Vec::new();
        let mut errors = 0;
        unsafe {
            let queue = &self.info_queue;
            for i in 0..queue.GetNumStoredMessages() {
                let mut len = 0usize;
                if queue.GetMessage(i, None, &mut len).is_err() || len == 0 {
                    continue;
                }
                let mut bytes = vec![0u64; len.div_ceil(8)];
                let m = bytes.as_mut_ptr().cast::<D3D12_MESSAGE>();
                if queue.GetMessage(i, Some(m), &mut len).is_err() {
                    continue;
                }
                let m = &*m;
                let text = String::from_utf8_lossy(std::slice::from_raw_parts(m.pDescription, m.DescriptionByteLength.saturating_sub(1))).into_owned();
                if m.Severity.0 <= D3D12_MESSAGE_SEVERITY_ERROR.0 {
                    errors += 1;
                }
                out.push(format!("severity {}: {text}", m.Severity.0));
            }
            queue.ClearStoredMessages();
        }
        (out, errors)
    }

    /// Prints the debug layer's messages; the errors among them (with LIQUID_GBV=1 the GPU-based validation's are only
    /// counted in GBV_ERRORS and printed, so that a run shows all of them)
    pub fn check(&self, when: &str) -> usize {
        let (messages, errors) = self.debug_messages();
        for m in &messages {
            println!("[d3d12] {when}: {m}");
        }
        if std::env::var("LIQUID_GBV").is_ok_and(|v| v == "1") {
            let gbv = messages.iter().filter(|m| m.contains("GPU-BASED VALIDATION")).count();
            GBV_ERRORS.fetch_add(gbv as i64, Ordering::Relaxed);
            return errors - gbv.min(errors);
        }
        errors
    }

    /// A bottom level over triangles (positions: float3 at `stride`; indices: u32, or none), opaque, built on the list
    pub fn blas(&self, vertices: u64, vertex_count: u32, stride: u64, indices: Option<(u64, u32)>) -> (ID3D12Resource, ID3D12Resource) {
        let geometry = D3D12_RAYTRACING_GEOMETRY_DESC {
            Type: D3D12_RAYTRACING_GEOMETRY_TYPE_TRIANGLES,
            Flags: D3D12_RAYTRACING_GEOMETRY_FLAG_OPAQUE,
            Anonymous: D3D12_RAYTRACING_GEOMETRY_DESC_0 {
                Triangles: D3D12_RAYTRACING_GEOMETRY_TRIANGLES_DESC {
                    Transform3x4: 0,
                    IndexFormat: if indices.is_some() { DXGI_FORMAT_R32_UINT } else { DXGI_FORMAT_UNKNOWN },
                    VertexFormat: DXGI_FORMAT_R32G32B32_FLOAT,
                    IndexCount: indices.map_or(0, |i| i.1),
                    VertexCount: vertex_count,
                    IndexBuffer: indices.map_or(0, |i| i.0),
                    VertexBuffer: D3D12_GPU_VIRTUAL_ADDRESS_AND_STRIDE { StartAddress: vertices, StrideInBytes: stride },
                },
            },
        };
        self.build(D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS {
            Type: D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL,
            Flags: D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE,
            NumDescs: 1,
            DescsLayout: D3D12_ELEMENTS_LAYOUT_ARRAY,
            Anonymous: D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS_0 { pGeometryDescs: &geometry },
        })
    }

    /// A top level with one instance (identity transform) of `blas`; returns (top level, its scratch, the instance buffer)
    pub fn tlas(&self, blas: &ID3D12Resource, instance_id: u32, mask: u32) -> (ID3D12Resource, ID3D12Resource, ID3D12Resource) {
        let instance = D3D12_RAYTRACING_INSTANCE_DESC {
            Transform: [1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0],
            _bitfield1: instance_id | (mask << 24),
            _bitfield2: (0x1 | 0x4) << 24, // TRIANGLE_CULL_DISABLE | FORCE_OPAQUE
            AccelerationStructure: unsafe { blas.GetGPUVirtualAddress() },
        };
        let instances = upload(&self.dev, as_bytes(&[instance]));
        let (tlas, scratch) = self.build(D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS {
            Type: D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_TOP_LEVEL,
            Flags: D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE,
            NumDescs: 1,
            DescsLayout: D3D12_ELEMENTS_LAYOUT_ARRAY,
            Anonymous: D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS_0 { InstanceDescs: unsafe { instances.GetGPUVirtualAddress() } },
        });
        (tlas, scratch, instances)
    }

    /// A top level of several instances: (bottom level, instance id, mask, the 3x4 transform's rows); the caller keeps the
    /// three returned buffers alive until the build ran
    pub fn tlas_many(&self, instances: &[(&ID3D12Resource, u32, u32, [f32; 12])]) -> (ID3D12Resource, ID3D12Resource, ID3D12Resource) {
        let descs: Vec<D3D12_RAYTRACING_INSTANCE_DESC> = instances
            .iter()
            .map(|&(blas, id, mask, transform)| D3D12_RAYTRACING_INSTANCE_DESC {
                Transform: transform,
                _bitfield1: id | (mask << 24),
                _bitfield2: (0x1 | 0x4) << 24, // TRIANGLE_CULL_DISABLE | FORCE_OPAQUE
                AccelerationStructure: unsafe { blas.GetGPUVirtualAddress() },
            })
            .collect();
        let buffer = upload(&self.dev, as_bytes(&descs));
        let (tlas, scratch) = self.build(D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS {
            Type: D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_TOP_LEVEL,
            Flags: D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE,
            NumDescs: descs.len() as u32,
            DescsLayout: D3D12_ELEMENTS_LAYOUT_ARRAY,
            Anonymous: D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS_0 { InstanceDescs: unsafe { buffer.GetGPUVirtualAddress() } },
        });
        (tlas, scratch, buffer)
    }

    fn build(&self, inputs: D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS) -> (ID3D12Resource, ID3D12Resource) {
        unsafe {
            let mut info = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO::default();
            self.dev.GetRaytracingAccelerationStructurePrebuildInfo(&inputs, &mut info);
            let result = buffer(&self.dev, info.ResultDataMaxSizeInBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE, true);
            let scratch = buffer(&self.dev, info.ScratchDataSizeInBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, true);
            self.list.BuildRaytracingAccelerationStructure(
                &D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC {
                    DestAccelerationStructureData: result.GetGPUVirtualAddress(),
                    Inputs: inputs,
                    SourceAccelerationStructureData: 0,
                    ScratchAccelerationStructureData: scratch.GetGPUVirtualAddress(),
                },
                None,
            );
            self.list.ResourceBarrier(&[uav_barrier()]);
            (result, scratch)
        }
    }
}

/// The bridge's shader-visible heap: 5 mesh ranges of 1024 (raw buffer views), the depth, the liquid's 9 slots; null
/// views everywhere until set
pub struct BridgeHeap {
    pub heap: ID3D12DescriptorHeap,
    pub step: u32,
    pub layout: LqHeapLayout,
    filler: ID3D12Resource,
}

impl BridgeHeap {
    pub fn new(dev: &ID3D12Device5) -> BridgeHeap {
        let layout = LqHeapLayout {
            mesh_indices: 0,
            mesh_uvs: 1024,
            mesh_uv1s: 2048,
            mesh_positions: 3072,
            mesh_prev_positions: 4096,
            depth: 5120,
            liquid: 5121,
        };
        unsafe {
            let heap: ID3D12DescriptorHeap = dev
                .CreateDescriptorHeap(&D3D12_DESCRIPTOR_HEAP_DESC {
                    Type: D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV,
                    NumDescriptors: 5130,
                    Flags: D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE,
                    NodeMask: 0,
                })
                .unwrap();
            let step = dev.GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
            // the mesh tables' free slots: views of a small empty buffer, not null views (WARP fetches the descriptors of
            // inactive lanes too, and a null one faults in its generated code; the liquid keeps such indices in the tables)
            let filler = upload(dev, &[0u8; 64]);
            let h = BridgeHeap { heap, step, layout, filler };
            for i in 0..5120 {
                h.raw_view(dev, Some(&h.filler), 16, i);
            }
            let depth = D3D12_SHADER_RESOURCE_VIEW_DESC {
                Format: DXGI_FORMAT_R32_FLOAT,
                ViewDimension: D3D12_SRV_DIMENSION_TEXTURE2D,
                Shader4ComponentMapping: D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING,
                Anonymous: D3D12_SHADER_RESOURCE_VIEW_DESC_0 { Texture2D: D3D12_TEX2D_SRV { MipLevels: 1, ..Default::default() } },
            };
            dev.CreateShaderResourceView(None::<&ID3D12Resource>, Some(&depth), h.at(5120));
            h
        }
    }

    pub fn at(&self, i: u32) -> D3D12_CPU_DESCRIPTOR_HANDLE {
        let start = unsafe { self.heap.GetCPUDescriptorHandleForHeapStart() };
        D3D12_CPU_DESCRIPTOR_HANDLE { ptr: start.ptr + (i * self.step) as usize }
    }

    /// A raw (ByteAddressBuffer) view of `words` 32-bit words in heap slot `i`
    pub fn raw_view(&self, dev: &ID3D12Device5, buffer: Option<&ID3D12Resource>, words: u32, i: u32) {
        let raw = D3D12_SHADER_RESOURCE_VIEW_DESC {
            Format: DXGI_FORMAT_R32_TYPELESS,
            ViewDimension: D3D12_SRV_DIMENSION_BUFFER,
            Shader4ComponentMapping: D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING,
            Anonymous: D3D12_SHADER_RESOURCE_VIEW_DESC_0 {
                Buffer: D3D12_BUFFER_SRV { FirstElement: 0, NumElements: words, StructureByteStride: 0, Flags: D3D12_BUFFER_SRV_FLAG_RAW },
            },
        };
        unsafe { dev.CreateShaderResourceView(buffer, Some(&raw), self.at(i)) };
    }

    pub fn create_info(&self, warp: &Warp) -> LqCreateInfo {
        LqCreateInfo {
            struct_size: std::mem::size_of::<LqCreateInfo>() as u32,
            descriptor_size: self.step,
            dev12: warp.dev.as_raw(),
            dev11: warp.dev11.as_raw(),
            queue: warp.queue.as_raw(),
            heap: self.heap.as_raw(),
            layout: self.layout,
            reserved: 0,
            log: Some(log_line),
            track_memory: Some(track),
        }
    }
}

/// One geometry record in u32 words: RtShaders.hlsl / Liquid.hlsl GeometryRecord, 224 bytes (2026-12-13: + the glow's light share
/// and its padding; the shaders take the stride from the struct, so every record built here must be this long)
pub const RECORD_WORDS: usize = 56;

/// A mesh in the bridge's tables (heap slot `slot` of the index, uv and position ranges) and its geometry record: CPU
/// copies for the liquid's owners, GPU buffers, the record (identity transform, positions in the tables: kind bit 2)
pub struct Mesh {
    pub positions: Vec<f32>, // x y z per vertex
    pub indices: Vec<u32>,
    pub uvs: Vec<f32>,
    pub gpu_positions: ID3D12Resource, // positions then normals
    pub gpu_indices: ID3D12Resource,
    pub gpu_uvs: ID3D12Resource,
    pub record: ID3D12Resource,
}

impl Mesh {
    pub fn new(warp: &Warp, heap: &BridgeHeap, slot: u32, positions: Vec<f32>, normal: [f32; 3], indices: Vec<u32>, uvs: Vec<f32>) -> Mesh {
        let mut both = positions.clone();
        for _ in 0..positions.len() / 3 {
            both.extend_from_slice(&normal);
        }
        let gpu_positions = upload(&warp.dev, as_bytes(&both));
        let gpu_indices = upload(&warp.dev, as_bytes(&indices));
        let gpu_uvs = upload(&warp.dev, as_bytes(&uvs));
        heap.raw_view(&warp.dev, Some(&gpu_positions), both.len() as u32, heap.layout.mesh_positions + slot);
        heap.raw_view(&warp.dev, Some(&gpu_indices), indices.len() as u32, heap.layout.mesh_indices + slot);
        heap.raw_view(&warp.dev, Some(&gpu_uvs), uvs.len() as u32, heap.layout.mesh_uvs + slot);
        // RtShaders.hlsl GeometryRecord (224 bytes, RECORD_WORDS): MeshSlot at 4, FirstIndex 8, Kind 28, PrevRow0-2 at 112, NowRow0-2 at 160
        let mut record = [0u32; RECORD_WORDS];
        record[1] = slot;
        record[7] = 4;
        for base in [112 / 4, 160 / 4] {
            for row in 0..3 {
                record[base + row * 4 + row] = 1.0f32.to_bits();
            }
        }
        let record = upload(&warp.dev, as_bytes(&record));
        Mesh { positions, indices, uvs, gpu_positions, gpu_indices, gpu_uvs, record }
    }

    /// A mesh with its own normals per vertex (an exported scene's: tests/gpu/scene.rs)
    pub fn with_normals(warp: &Warp, heap: &BridgeHeap, slot: u32, positions: Vec<f32>, normals: Vec<f32>, indices: Vec<u32>, uvs: Vec<f32>) -> Mesh {
        let mut mesh = Mesh::new(warp, heap, slot, positions.clone(), [0.0, 1.0, 0.0], indices, uvs);
        let mut both = positions;
        both.extend_from_slice(&normals);
        mesh.gpu_positions = upload(&warp.dev, as_bytes(&both));
        heap.raw_view(&warp.dev, Some(&mesh.gpu_positions), both.len() as u32, heap.layout.mesh_positions + slot);
        mesh
    }

    pub fn owner(&self, mesh: i32, slot: u32) -> LqRecordOwner {
        LqRecordOwner {
            vertices: self.positions.as_ptr(),
            indices: self.indices.as_ptr(),
            vertex_floats: self.positions.len() as u32,
            index_count: self.indices.len() as u32,
            mesh,
            material: 0,
            slot,
            kind: 4,
            room: 0,
            uv1: 0,
            area_scale: 1.0,
            reserved: 0,
        }
    }
}

/// The wetness atlas as Unity sees it (its D3D11 view from lq_get_atlas), read back through a staging copy: per texel
/// (clear film um, turbid film um), decoded
pub fn read_atlas(warp: &Warp) -> (u32, Vec<[f32; 2]>) {
    let (w, all) = read_atlas_all(warp);
    (w, all.iter().map(|t| [t[0], t[1]]).collect())
}

/// read_atlas, all four channels: clear film um, turbid film um, soaked (0..1), dried residue um
pub fn read_atlas_all(warp: &Warp) -> (u32, Vec<[f32; 4]>) {
    unsafe {
        let (mut w, mut h, mut encoding, mut generation) = (0, 0, 0, 0);
        let view = kks_liquid::lq_get_atlas(&mut w, &mut h, &mut encoding, &mut generation);
        assert!(!view.is_null(), "no atlas");
        let view = ID3D11ShaderResourceView::from_raw_borrowed(&view).unwrap();
        let texture: ID3D11Texture2D = view.GetResource().unwrap().cast().unwrap();
        let mut desc = D3D11_TEXTURE2D_DESC::default();
        texture.GetDesc(&mut desc);
        desc.Usage = D3D11_USAGE_STAGING;
        desc.BindFlags = 0;
        desc.MiscFlags = 0;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ.0 as u32;
        let mut staging: Option<ID3D11Texture2D> = None;
        warp.dev11.CreateTexture2D(&desc, None, Some(&mut staging)).unwrap();
        let staging = staging.unwrap();
        warp.context11.CopyResource(&staging, &texture);
        let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
        warp.context11.Map(&staging, 0, D3D11_MAP_READ, 0, Some(&mut mapped)).unwrap();
        let mut out = vec![[0.0f32; 4]; (desc.Width * desc.Height) as usize];
        for y in 0..desc.Height {
            let row = mapped.pData.cast::<u8>().add((y * mapped.RowPitch) as usize);
            for x in 0..desc.Width {
                let at = (y * desc.Width + x) as usize;
                out[at] = if encoding == 1 {
                    // 8 bits, the films and the residue log2-encoded: um = 2^(10 v) - 1
                    let c = |i: usize| *row.add(x as usize * 4 + i) as f32 / 255.0;
                    [(c(0) * 10.0).exp2() - 1.0, (c(1) * 10.0).exp2() - 1.0, c(2), (c(3) * 10.0).exp2() - 1.0]
                } else {
                    let half = |i: usize| f16_to_f32(std::ptr::read_unaligned(row.add(x as usize * 8 + i * 2).cast::<u16>()));
                    [half(0), half(1), half(2), half(3)]
                };
            }
        }
        warp.context11.Unmap(&staging, 0);
        (desc.Width, out)
    }
}

/// The liquid of each atlas texel's films (lq_get_atlas_types, read back as Unity sees it): per texel the clear film's liquid
/// type + 1 and the turbid film's, 0 none (design section 50)
pub fn read_atlas_types(warp: &Warp) -> (u32, Vec<[u8; 2]>) {
    unsafe {
        let view = kks_liquid::lq_get_atlas_types();
        assert!(!view.is_null(), "no atlas types");
        let view = ID3D11ShaderResourceView::from_raw_borrowed(&view).unwrap();
        let texture: ID3D11Texture2D = view.GetResource().unwrap().cast().unwrap();
        let mut desc = D3D11_TEXTURE2D_DESC::default();
        texture.GetDesc(&mut desc);
        desc.Usage = D3D11_USAGE_STAGING;
        desc.BindFlags = 0;
        desc.MiscFlags = 0;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ.0 as u32;
        let mut staging: Option<ID3D11Texture2D> = None;
        warp.dev11.CreateTexture2D(&desc, None, Some(&mut staging)).unwrap();
        let staging = staging.unwrap();
        warp.context11.CopyResource(&staging, &texture);
        let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
        warp.context11.Map(&staging, 0, D3D11_MAP_READ, 0, Some(&mut mapped)).unwrap();
        let mut out = vec![[0u8; 2]; (desc.Width * desc.Height) as usize];
        for y in 0..desc.Height {
            let row = mapped.pData.cast::<u8>().add((y * mapped.RowPitch) as usize);
            for x in 0..desc.Width {
                out[(y * desc.Width + x) as usize] = [*row.add(x as usize * 2), *row.add(x as usize * 2 + 1)];
            }
        }
        warp.context11.Unmap(&staging, 0);
        (desc.Width, out)
    }
}

/// P2: the liquid's surface as Unity sees it (its two D3D11 views from lq_get_surface), read back through staging copies:
/// per texel A (normal octahedral xy, front distance m, thickness mm) and B (bytes: light reach 0 1, 2 3, type, flags)
pub fn read_surface(warp: &Warp) -> (u32, u32, Vec<[f32; 4]>, Vec<[u8; 4]>) {
    unsafe {
        let (mut second, mut w, mut h) = (std::ptr::null_mut(), 0, 0);
        let first = kks_liquid::lq_get_surface(&mut second, &mut w, &mut h);
        assert!(!first.is_null() && !second.is_null() && w > 0 && h > 0, "no liquid surface");
        let staged = |view: *mut c_void| -> (ID3D11Texture2D, D3D11_TEXTURE2D_DESC) {
            let view = ID3D11ShaderResourceView::from_raw_borrowed(&view).unwrap();
            let texture: ID3D11Texture2D = view.GetResource().unwrap().cast().unwrap();
            let mut desc = D3D11_TEXTURE2D_DESC::default();
            texture.GetDesc(&mut desc);
            desc.Usage = D3D11_USAGE_STAGING;
            desc.BindFlags = 0;
            desc.MiscFlags = 0;
            desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ.0 as u32;
            let mut staging: Option<ID3D11Texture2D> = None;
            warp.dev11.CreateTexture2D(&desc, None, Some(&mut staging)).unwrap();
            let staging = staging.unwrap();
            warp.context11.CopyResource(&staging, &texture);
            (staging, desc)
        };
        let (sa, da) = staged(first);
        let (sb, db) = staged(second);
        let n = (da.Width * da.Height) as usize;
        let mut a = vec![[0.0f32; 4]; n];
        let mut b = vec![[0u8; 4]; n];
        let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
        warp.context11.Map(&sa, 0, D3D11_MAP_READ, 0, Some(&mut mapped)).unwrap();
        for y in 0..da.Height {
            let row = mapped.pData.cast::<u8>().add((y * mapped.RowPitch) as usize);
            for x in 0..da.Width {
                let half = |i: usize| f16_to_f32(std::ptr::read_unaligned(row.add(x as usize * 8 + i * 2).cast::<u16>()));
                a[(y * da.Width + x) as usize] = [half(0), half(1), half(2), half(3)];
            }
        }
        warp.context11.Unmap(&sa, 0);
        warp.context11.Map(&sb, 0, D3D11_MAP_READ, 0, Some(&mut mapped)).unwrap();
        for y in 0..db.Height {
            let row = mapped.pData.cast::<u8>().add((y * mapped.RowPitch) as usize);
            for x in 0..db.Width {
                let at = (y * db.Width + x) as usize;
                b[at] = [*row.add(x as usize * 4), *row.add(x as usize * 4 + 1), *row.add(x as usize * 4 + 2), *row.add(x as usize * 4 + 3)];
            }
        }
        warp.context11.Unmap(&sb, 0);
        (da.Width, da.Height, a, b)
    }
}

/// An 8-bit RGB PNG (stored deflate blocks: nothing to depend on), for looking at what a check rendered
pub fn write_png(path: &std::path::Path, width: u32, height: u32, rgb: &[u8]) {
    let mut crc_table = [0u32; 256];
    for (n, entry) in crc_table.iter_mut().enumerate() {
        let mut c = n as u32;
        for _ in 0..8 {
            c = if c & 1 != 0 { 0xEDB8_8320 ^ (c >> 1) } else { c >> 1 };
        }
        *entry = c;
    }
    let crc = |bytes: &[u8]| !bytes.iter().fold(!0u32, |c, &b| crc_table[((c ^ u32::from(b)) & 0xFF) as usize] ^ (c >> 8));
    let mut raw = Vec::with_capacity((width * 3 + 1) as usize * height as usize);
    for y in 0..height as usize {
        raw.push(0u8); // no filter
        raw.extend_from_slice(&rgb[y * width as usize * 3..(y + 1) * width as usize * 3]);
    }
    let mut z = vec![0x78u8, 0x01];
    for (i, block) in raw.chunks(65535).enumerate() {
        let last = (i + 1) * 65535 >= raw.len();
        z.push(u8::from(last));
        let len = block.len() as u16;
        z.extend_from_slice(&len.to_le_bytes());
        z.extend_from_slice(&(!len).to_le_bytes());
        z.extend_from_slice(block);
    }
    let (mut a, mut b) = (1u32, 0u32);
    for &byte in &raw {
        a = (a + u32::from(byte)) % 65521;
        b = (b + a) % 65521;
    }
    z.extend_from_slice(&((b << 16) | a).to_be_bytes());
    let mut out = vec![0x89, b'P', b'N', b'G', 0x0D, 0x0A, 0x1A, 0x0A];
    let mut chunk = |kind: &[u8; 4], data: &[u8]| {
        out.extend_from_slice(&(data.len() as u32).to_be_bytes());
        let mut body = kind.to_vec();
        body.extend_from_slice(data);
        out.extend_from_slice(&body);
        out.extend_from_slice(&crc(&body).to_be_bytes());
    };
    let mut header = Vec::new();
    header.extend_from_slice(&width.to_be_bytes());
    header.extend_from_slice(&height.to_be_bytes());
    header.extend_from_slice(&[8, 2, 0, 0, 0]);
    chunk(b"IHDR", &header);
    chunk(b"IDAT", &z);
    chunk(b"IEND", &[]);
    std::fs::write(path, out).unwrap();
}

pub fn f16_to_f32(h: u16) -> f32 {
    let sign = ((h as u32) & 0x8000) << 16;
    let exp = ((h >> 10) & 0x1F) as u32;
    let mant = (h & 0x3FF) as u32;
    let bits = if exp == 0 {
        if mant == 0 {
            sign
        } else {
            let mut e = 113u32;
            let mut m = mant;
            while m & 0x400 == 0 {
                m <<= 1;
                e -= 1;
            }
            sign | (e << 23) | ((m & 0x3FF) << 13)
        }
    } else if exp == 31 {
        sign | 0x7F80_0000 | (mant << 13)
    } else {
        sign | ((exp + 112) << 23) | (mant << 13)
    };
    f32::from_bits(bits)
}

/// A mesh's rectangle in the atlas (texels): x0, y0, width, height
pub fn rect_of(mesh: i32, atlas_size: u32) -> Option<(u32, u32, u32, u32)> {
    let mut ids = [0i32; 64];
    let mut st = [0f32; 256];
    let mut sets = [0i32; 64];
    let n = unsafe { kks_liquid::lq_get_rects(ids.as_mut_ptr(), st.as_mut_ptr(), sets.as_mut_ptr(), 64) };
    let s = atlas_size as f32;
    (0..n.max(0) as usize).find(|&i| ids[i] == mesh).map(|i| {
        let r = &st[i * 4..i * 4 + 4];
        ((r[2] * s).round() as u32, (r[3] * s).round() as u32, (r[0] * s).round() as u32, (r[1] * s).round() as u32)
    })
}

pub fn ledger(i: usize) -> i64 {
    LEDGER[i].load(Ordering::Relaxed)
}

/// LIQUID_DUMP: a layer's particles from the last frame (lq_debug_dump; position, state, mass, the attached layer's height,
/// its open contact line directions, the layer acceleration, the velocity)
pub fn dump(layer: i32) -> Vec<[f32; kks_liquid::system::DUMP_FLOATS]> {
    let mut out = vec![0.0f32; 300_000 * kks_liquid::system::DUMP_FLOATS];
    let n = unsafe { kks_liquid::lq_debug_dump(layer, out.as_mut_ptr(), out.len() as i32) } as usize;
    out.chunks_exact(kks_liquid::system::DUMP_FLOATS).take(n).map(|c| c.try_into().unwrap()).collect()
}

/// LIQUID_DUMP: the attached layer in numbers: its columns' height H (inside: no open contact line; at the edge), their
/// nearest neighbour, how far the layer reaches from its centre, the fastest; printed as `name: ...`
pub fn layer_report(name: &str, particles: &[[f32; kks_liquid::system::DUMP_FLOATS]]) {
    let attached: Vec<_> = particles.iter().filter(|p| p[3] == 2.0).collect();
    if attached.is_empty() {
        println!("{name}: no attached particles");
        return;
    }
    let pct = |v: &mut Vec<f32>, q: f32| -> f32 {
        if v.is_empty() {
            return f32::NAN;
        }
        v.sort_by(|a, b| a.partial_cmp(b).unwrap());
        v[((v.len() - 1) as f32 * q) as usize]
    };
    let mut inner: Vec<f32> = attached.iter().filter(|p| p[6] == 0.0).map(|p| p[5] * 1e3).collect();
    let mut edge: Vec<f32> = attached.iter().filter(|p| p[6] > 0.0).map(|p| p[5] * 1e3).collect();
    let lone = attached.iter().filter(|p| p[6] >= 13.0).count();
    let some = attached.iter().filter(|p| p[6] > 0.0 && p[6] <= 4.0).count();
    let half = attached.iter().filter(|p| p[6] > 4.0 && p[6] < 13.0).count();
    let n = attached.len() as f32;
    let centre = attached.iter().fold([0.0f32; 3], |c, p| [c[0] + p[0] / n, c[1] + p[1] / n, c[2] + p[2] / n]);
    let mut reach: Vec<f32> = attached.iter().map(|p| ((p[0] - centre[0]).powi(2) + (p[2] - centre[2]).powi(2)).sqrt() * 100.0).collect();
    let mut nearest: Vec<f32> = attached
        .iter()
        .map(|p| {
            attached
                .iter()
                .filter(|q| !std::ptr::eq(*p, **q))
                .map(|q| ((p[0] - q[0]).powi(2) + (p[1] - q[1]).powi(2) + (p[2] - q[2]).powi(2)).sqrt())
                .fold(f32::INFINITY, f32::min)
                * 1e3
        })
        .collect();
    if std::env::var_os("LIQUID_DUMP_PAIRS").is_some() {
        // a few particles with another (nearly) on the same spot, and all particles' count of such partners
        let mut shown = 0;
        let mut stacked = 0;
        for (a, p) in particles.iter().enumerate() {
            for (b, q) in particles.iter().enumerate().skip(a + 1) {
                let d = ((p[0] - q[0]).powi(2) + (p[1] - q[1]).powi(2) + (p[2] - q[2]).powi(2)).sqrt();
                if d < 5e-5 {
                    stacked += 1;
                    if shown < 4 {
                        println!("  stacked {a} {b} at {:.5}: {p:?} / {q:?}", d * 1e3);
                        shown += 1;
                    }
                }
            }
        }
        println!("  {stacked} pairs closer than 0.05 mm of {} particles", particles.len());
    }
    let fastest = attached.iter().map(|p| (p[10] * p[10] + p[11] * p[11] + p[12] * p[12]).sqrt()).fold(0.0f32, f32::max);
    let accel = attached.iter().map(|p| (p[7] * p[7] + p[8] * p[8] + p[9] * p[9]).sqrt()).fold(0.0f32, f32::max);
    println!(
        "{name}: {} attached ({} inside, {} with an open contact line: {some} 1-4 of 16 directions, {half} 5-12, {lone} 13-16); H inside {:.2} / {:.2} / {:.2} mm (10 / 50 / 90 %), at the edge {:.2} mm; nearest {:.1} / {:.1} / {:.1} mm; reach 50 / 90 % {:.1} / {:.1} cm; fastest {:.0} mm/s; largest layer accel {:.2} m/s2",
        attached.len(),
        inner.len(),
        edge.len(),
        pct(&mut inner, 0.1),
        pct(&mut inner, 0.5),
        pct(&mut inner, 0.9),
        pct(&mut edge, 0.5),
        pct(&mut nearest, 0.1),
        pct(&mut nearest, 0.5),
        pct(&mut nearest, 0.9),
        pct(&mut reach, 0.5),
        pct(&mut reach, 0.9),
        fastest * 1e3,
        accel
    );
}
