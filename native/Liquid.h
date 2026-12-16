// KKS RT Bridge, the liquid line: the bridge's side of the GPU particle liquid (docs/liquid: the design, the interface, the
// Rust host).
//
// The liquid's host is Rust (native/rust/kks_liquid, a static library linked into this DLL; its C ABI in kks_liquid.h). This
// header only forwards: RTBridge.cpp calls liquid::Create at init, liquid::Record once per frame after the top-level build
// (it hands over the TLAS, the geometry records, the heap and the camera), liquid::EndFrame after the ray tracing passes and
// liquid::Destroy at shutdown; the C# side calls the RTB_Liquid* exports at the end. Nothing here may take the bridge down:
// a failure turns the liquid off and logs; the bridge goes on.
#pragma once

#include <windows.h>
#include <d3d11_4.h>
#include <d3d12.h>

#include <atomic>
#include <cstdint>
#include <vector>

#include "kks_liquid.h"
#ifdef KKSRT_NO_LIQUID
#include "kks_liquid_stub.h" // the release build (build.ps1 -Release): no liquid host; lq_create fails, the bridge goes on dry
#endif

extern "C" __declspec(dllexport) void RTB_TrackMemory(int category, long long deltaBytes);

namespace liquid
{
    constexpr UINT NoSlot = 0xFFFFFFFFu;
    // the liquid's own descriptors after the bridge's (HEAP_SLOTS in system.rs): 0 the debug texture's UAV, 1 the wetness
    // atlas' UAV, 2 its SRV (the ray tracing's hits), 3 the records' wetness rectangles (SRV, the hits), 4 the geometry map,
    // 5 - 7 the liquid's surface, 8 the atlas' liquid types
    constexpr UINT HeapSlots = 9;

    // per geometry record of the frame (RTBridge.cpp fills it next to its records)
    struct RecordOwner
    {
        int mesh = 0;           // the mesh's id (Unity renderer instance id)
        int material = 0;       // the submesh's material id
        uint32_t slot = NoSlot; // its descriptor slot (index / position views)
        uint32_t kind = 0;      // the record's Kind
        bool room = false;
        // P1: the mesh's own vertices (x y z, mesh space; a skinned mesh's rest pose) and triangles for its area, the
        // transform's area scale, whether its uv1 (lightmap coordinates, unique) is in the bridge's tables
        const std::vector<float>* vertices = nullptr;
        const std::vector<uint32_t>* indices = nullptr;
        float areaScale = 1.0f;
        bool uv1 = false;
    };

    struct HeapLayout
    {
        UINT meshIndices = 0, meshUVs = 0, meshUV1s = 0, meshPositions = 0, meshPrevPositions = 0, depth = 0, liquid = 0;
    };

    struct FrameInputs
    {
        ID3D12GraphicsCommandList4* list = nullptr;
        UINT slot = 0;        // the bridge's frame slot: its upload buffers are reused only after that slot's fence
        int frame = -1;
        bool camera = false;  // a camera frame with its snapshot (the liquid runs only then)
        D3D12_GPU_VIRTUAL_ADDRESS tlas = 0, records = 0;
        UINT recordCount = 0;
        const std::vector<RecordOwner>* owners = nullptr;
        ID3D12DescriptorHeap* heap = nullptr;
        bool depthReadable = false;
        UINT depthWidth = 0, depthHeight = 0;
        bool bottomUp = false;
        float cameraPos[3] = {};
        float viewProj[16] = {};
        float invGpuViewProj[16] = {};
        bool viewProjValid = false;
    };

    using LogFunction = void (*)(const char* format, ...);

    inline LogFunction g_log = nullptr;
    // the liquid off for good: a panic inside the Rust host (it logged it), or its ABI does not match. Nothing is called any
    // more but lq_destroy (which still releases everything)
    inline std::atomic<bool> g_off{false};

    inline void LogLine(const char* line)
    {
        if (g_log)
            g_log("%s", line);
    }

    // a call's status: LQ_PANIC / LQ_OFF turn the liquid off here too
    inline int32_t Check(int32_t status)
    {
        if ((status == LQ_PANIC || status == LQ_OFF) && !g_off.exchange(true))
            LogLine("liquid: the Rust host stopped (see the line above): the liquid stays off until the game restarts");
        return status;
    }

    // ---- RTBridge.cpp's calls (render thread)

    inline void Create(ID3D12Device5* dev12, ID3D11Device5* dev11, ID3D12CommandQueue* queue, ID3D12DescriptorHeap* heap, UINT descriptorSize,
                       const HeapLayout& layout, LogFunction log)
    {
        g_log = log;
        if (lq_abi_version() != KKS_LIQUID_ABI_VERSION)
        {
            g_off = true;
            LogLine("liquid: the Rust host's ABI does not match kks_liquid.h: the liquid is off");
            return;
        }
        LqCreateInfo info = {};
        info.structSize = sizeof(info);
        info.descriptorSize = descriptorSize;
        info.dev12 = dev12;
        info.dev11 = dev11;
        info.queue = queue;
        info.heap = heap;
        info.layout = {layout.meshIndices, layout.meshUVs, layout.meshUV1s, layout.meshPositions, layout.meshPrevPositions, layout.depth, layout.liquid};
        info.log = &LogLine;
        info.trackMemory = &RTB_TrackMemory;
        Check(lq_create(&info)); // failing only leaves the liquid off (logged)
    }

    inline void Record(const FrameInputs& in)
    {
        if (g_off)
            return;
        static std::vector<LqRecordOwner> owners; // render thread only; reused frame to frame
        owners.clear();
        if (in.owners)
            for (const RecordOwner& o : *in.owners)
            {
                LqRecordOwner c = {};
                c.vertices = o.vertices ? o.vertices->data() : nullptr;
                c.vertexFloats = o.vertices ? static_cast<uint32_t>(o.vertices->size()) : 0u;
                c.indices = o.indices ? o.indices->data() : nullptr;
                c.indexCount = o.indices ? static_cast<uint32_t>(o.indices->size()) : 0u;
                c.mesh = o.mesh;
                c.material = o.material;
                c.slot = o.slot;
                c.kind = o.kind;
                c.room = o.room ? 1 : 0;
                c.uv1 = o.uv1 ? 1 : 0;
                c.areaScale = o.areaScale;
                owners.push_back(c);
            }
        LqFrame f = {};
        f.list = in.list;
        f.heap = in.heap;
        f.owners = owners.data();
        f.ownerCount = static_cast<uint32_t>(owners.size());
        f.tlas = in.tlas;
        f.records = in.records;
        f.recordCount = in.recordCount;
        f.slot = in.slot;
        f.frame = in.frame;
        f.camera = in.camera ? 1 : 0;
        f.depthReadable = in.depthReadable ? 1 : 0;
        f.depthWidth = in.depthWidth;
        f.depthHeight = in.depthHeight;
        f.bottomUp = in.bottomUp ? 1 : 0;
        f.viewProjValid = in.viewProjValid ? 1 : 0;
        for (int i = 0; i < 3; i++)
            f.cameraPos[i] = in.cameraPos[i];
        for (int i = 0; i < 16; i++)
        {
            f.viewProj[i] = in.viewProj[i];
            f.invGpuViewProj[i] = in.invGpuViewProj[i];
        }
        Check(lq_record(&f));
    }

    // after the bridge's ray tracing passes, before the command list closes
    inline void EndFrame(ID3D12GraphicsCommandList4* list)
    {
        if (!g_off)
            Check(lq_end_frame(list));
    }

    // after the bridge waited for the GPU (also when off: it still releases everything)
    inline void Destroy() { lq_destroy(); }
} // namespace liquid

// ---- exports for the C# side (managed/Liquid/LiquidNative.cs): arguments in docs/liquid, the interface, and kks_liquid.h.
// Their signatures are the C# side's (unchanged); off, they do nothing (the getters give 0 / null, Commit -1)

#define LIQUID_API extern "C" __declspec(dllexport)

LIQUID_API void RTB_LiquidSettings(const float* values, int count)
{
    if (!liquid::g_off)
        liquid::Check(lq_settings(values, count));
}
LIQUID_API void RTB_LiquidSetType(int index, const float* values, int count)
{
    if (!liquid::g_off)
        liquid::Check(lq_set_type(index, values, count));
}
LIQUID_API void RTB_LiquidSetWetting(int index, const float* values, int count)
{
    if (!liquid::g_off)
        liquid::Check(lq_set_wetting(index, values, count));
}
LIQUID_API void RTB_LiquidSetMeshDensity(int meshId, float cover, float scale)
{
    if (!liquid::g_off)
        liquid::Check(lq_set_mesh_density(meshId, cover, scale));
}
LIQUID_API void RTB_LiquidSetMesh(int meshId, int flags, int profile)
{
    if (!liquid::g_off)
        liquid::Check(lq_set_mesh(meshId, flags, profile));
}
// (2026-11-17) the meshes whose pose this frame is a jump, not motion (every frame; count 0: none)
LIQUID_API void RTB_LiquidSurfaceJumps(const int* meshIds, int count)
{
    if (!liquid::g_off)
        liquid::Check(lq_surface_jumps(meshIds, count));
}
LIQUID_API int RTB_LiquidMeshRecords(int meshId)
{
    return liquid::g_off ? -1 : lq_mesh_records(meshId);
}
// diagnostics: the flags the native side holds for a mesh (bit 0 closed, bit 1 passed through), -1 none
LIQUID_API int RTB_LiquidMeshFlags(int meshId)
{
    return liquid::g_off ? -1 : lq_mesh_flags(meshId);
}
// (design section 54) a picture of the liquid's world: asked for, read back when ready (RGBA8), the records it showed
LIQUID_API int RTB_LiquidWorldRequest(float cx, float cy, float cz, float extent, float room, int cell)
{
    return liquid::g_off ? -1 : lq_world_request(cx, cy, cz, extent, room, cell);
}
LIQUID_API int RTB_LiquidWorldResult(int* width, int* height, uint32_t* texels, int capacity)
{
    return liquid::g_off ? 0 : lq_world_result(width, height, texels, capacity);
}
LIQUID_API int RTB_LiquidWorldRecords(int* out, int capacity)
{
    return liquid::g_off ? 0 : lq_world_records(out, capacity);
}
LIQUID_API void RTB_LiquidSetMaterial(int materialId, int profile)
{
    if (!liquid::g_off)
        liquid::Check(lq_set_material(materialId, profile));
}
LIQUID_API int RTB_LiquidCommit(int frame, double time, int emitterCount, const float* emitters, int boxCount, const float* boxes)
{
    if (liquid::g_off)
        return -1;
    const int32_t r = liquid::Check(lq_commit(frame, time, emitterCount, emitters, boxCount, boxes));
    return r == LQ_OK ? 0 : -1;
}
LIQUID_API void RTB_LiquidClear()
{
    if (!liquid::g_off)
        liquid::Check(lq_clear());
}
// (2026-11-18) everything the liquid holds back to a scene just entered: RTB_LiquidClear's particles, and the wetness atlas
// (films, soaked, residue), the volume ledger, the liquid's clocks, the AMPM worker's seed (lq_reset); the next frame does it
LIQUID_API void RTB_LiquidReset()
{
    if (!liquid::g_off)
        liquid::Check(lq_reset());
}
LIQUID_API int RTB_LiquidGetStats(int* counts, int countCapacity, float* ms, int msCapacity)
{
    if (liquid::g_off)
        return 0;
    const int32_t r = liquid::Check(lq_get_stats(counts, countCapacity, ms, msCapacity));
    return r > 0 ? r : 0;
}
LIQUID_API void* RTB_LiquidGetDebugView(int* width, int* height)
{
    return liquid::g_off ? nullptr : lq_get_debug_view(width, height);
}
LIQUID_API int RTB_LiquidDepositSurface(int meshId, float u0, float v0, float u1, float v1, float clearMicrometres, float turbidMicrometres)
{
    if (liquid::g_off)
        return -1;
    const int32_t r = liquid::Check(lq_deposit_surface(meshId, u0, v0, u1, v1, clearMicrometres, turbidMicrometres));
    return r == LQ_OK || r == -2 ? r : -1;
}
LIQUID_API void RTB_LiquidLights(const float* values, int count)
{
    if (!liquid::g_off)
        liquid::Check(lq_set_lights(values, count));
}
LIQUID_API void* RTB_LiquidGetSurface(void** second, int* width, int* height)
{
    if (liquid::g_off)
    {
        if (second)
            *second = nullptr;
        return nullptr;
    }
    return lq_get_surface(second, width, height);
}
LIQUID_API void* RTB_LiquidGetAtlas(int* width, int* height, int* encoding, int* generation)
{
    return liquid::g_off ? nullptr : lq_get_atlas(width, height, encoding, generation);
}
// the liquid of each atlas texel's films (D3D11 view, the atlas' size): R8G8_UNORM, the clear film's liquid type + 1 and the
// turbid film's (x 255), 0 none; null while there is none (design section 50)
LIQUID_API void* RTB_LiquidGetAtlasTypes()
{
    return liquid::g_off ? nullptr : lq_get_atlas_types();
}
LIQUID_API int RTB_LiquidGetRects(int* ids, float* st4, int* uvSets, int capacity)
{
    if (liquid::g_off)
        return 0;
    const int32_t r = liquid::Check(lq_get_rects(ids, st4, uvSets, capacity));
    return r > 0 ? r : 0;
}
