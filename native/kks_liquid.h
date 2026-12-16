/* KKS RT Bridge, the liquid line: the C ABI of its host (native/rust/kks_liquid, Rust, linked into KKS_RTBridgeNative.dll
 * as a static library). docs/liquid: the design, the interface, the Rust host. MIT.
 *
 * Threads: the render thread calls lq_create, lq_record, lq_end_frame and lq_destroy; the C# side's calls (lq_settings ...
 * lq_get_rects, the same arguments as the RTB_Liquid* exports in Liquid.h) come from the main thread. Nothing here takes the
 * bridge down: every call runs inside catch_unwind (the Rust release profile keeps panic = "unwind"). A panic logs, returns
 * LQ_PANIC (NULL from the two view getters) and turns the liquid off for good: every later call but lq_destroy returns
 * LQ_OFF (NULL), and Liquid.h stops calling. lq_destroy still releases everything.
 *
 * Keep the structs in step with native/rust/kks_liquid/src/abi.rs (the sizes are checked on both sides). */
#ifndef KKS_LIQUID_H
#define KKS_LIQUID_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define KKS_LIQUID_ABI_VERSION 2u

/* status codes */
#define LQ_OK 0
#define LQ_BAD_ARGUMENTS (-1)
#define LQ_UNAVAILABLE (-2) /* lq_create: the system could not be made (logged; the liquid stays off) */
#define LQ_OFF (-3)         /* off since an earlier panic */
#define LQ_PANIC (-100)     /* a panic inside this call (logged): the liquid is off from now on */

typedef void (*LqLogFn)(const char* line);                         /* one line, UTF-8, no format */
typedef void (*LqTrackMemoryFn)(int32_t category, int64_t deltaBytes); /* RTB_TrackMemory */

/* where the bridge's shader-visible heap keeps what the liquid reads */
typedef struct LqHeapLayout {
    uint32_t meshIndices, meshUVs, meshUV1s, meshPositions, meshPrevPositions, depth;
    uint32_t liquid; /* the liquid's own slots (8): 0 debug UAV, 1 atlas UAV, 2 atlas SRV, 3 wet records SRV, rest spare */
} LqHeapLayout;

typedef struct LqCreateInfo {
    uint32_t structSize; /* sizeof(LqCreateInfo) */
    uint32_t descriptorSize;
    void* dev12; /* ID3D12Device5 */
    void* dev11; /* ID3D11Device5 (Unity's) */
    void* queue; /* ID3D12CommandQueue (the timestamps' frequency) */
    void* heap;  /* ID3D12DescriptorHeap, shader visible */
    LqHeapLayout layout;
    uint32_t reserved;
    LqLogFn log;
    LqTrackMemoryFn trackMemory;
} LqCreateInfo;

/* per geometry record of the frame */
typedef struct LqRecordOwner {
    const float* vertices;   /* the mesh's own vertices (x y z, mesh space; a skinned mesh's rest pose), or NULL */
    const uint32_t* indices; /* its triangles, or NULL */
    uint32_t vertexFloats;
    uint32_t indexCount;
    int32_t mesh;     /* the mesh's id (Unity renderer instance id) */
    int32_t material; /* the submesh's material id */
    uint32_t slot;    /* its descriptor slot (index / position views); 0xFFFFFFFF none */
    uint32_t kind;    /* the record's Kind */
    int32_t room;
    int32_t uv1;     /* its uv1 (lightmap coordinates, unique) is in the bridge's tables */
    float areaScale; /* the transform's area scale */
    uint32_t reserved;
} LqRecordOwner;

typedef struct LqFrame {
    void* list; /* ID3D12GraphicsCommandList4, open */
    void* heap; /* ID3D12DescriptorHeap (the one given at create) */
    const LqRecordOwner* owners;
    uint64_t tlas, records; /* GPU virtual addresses: the frame's top level, the geometry records */
    uint32_t ownerCount;
    uint32_t recordCount;
    uint32_t slot; /* the bridge's frame slot: its upload buffers are reused only after that slot's fence */
    int32_t frame;
    int32_t camera; /* a camera frame with its snapshot (the liquid runs only then) */
    int32_t depthReadable;
    uint32_t depthWidth, depthHeight;
    int32_t bottomUp;
    int32_t viewProjValid;
    float cameraPos[3];
    float viewProj[16];
    float invGpuViewProj[16];
} LqFrame;

#ifdef __cplusplus
static_assert(sizeof(LqHeapLayout) == 28, "abi.rs LqHeapLayout");
static_assert(sizeof(LqCreateInfo) == 88, "abi.rs LqCreateInfo");
static_assert(sizeof(LqRecordOwner) == 56, "abi.rs LqRecordOwner");
static_assert(sizeof(LqFrame) == 224, "abi.rs LqFrame");
#endif

uint32_t lq_abi_version(void);
/* the calls returning int32_t give LQ_OK or a status code above (lq_get_stats: 1 written, 0 no liquid system;
 * lq_get_rects: how many rectangles; lq_deposit_surface: -2 too many waiting); the view getters give NULL when off */
int32_t lq_create(const LqCreateInfo* info);
/* one frame: after the top level is built, before the ray tracing passes */
int32_t lq_record(const LqFrame* frame);
/* after the bridge's ray tracing passes, before the command list closes */
int32_t lq_end_frame(void* list);
/* after the bridge waited for the GPU (also after a panic) */
int32_t lq_destroy(void);

int32_t lq_settings(const float* values, int32_t count);
int32_t lq_set_type(int32_t index, const float* values, int32_t count);
int32_t lq_set_wetting(int32_t index, const float* values, int32_t count);
int32_t lq_set_mesh(int32_t meshId, int32_t flags, int32_t profile);
int32_t lq_set_mesh_density(int32_t meshId, float cover, float scale);
/* diagnostics: how many of the last frame's records were the mesh's (0: the liquid does not collide with it) */
int32_t lq_mesh_records(int32_t meshId);
int32_t lq_mesh_flags(int32_t meshId);
/* (2026-11-17) the meshes (renderer ids) whose pose this frame is no motion from the last (an animator switched with no blend):
   the liquid takes no velocity from their motion this frame; called every frame (count 0: none) */
int32_t lq_surface_jumps(const int32_t* meshIds, int32_t count);
/* (design section 54) a picture of the liquid's world: asked for, then read back when ready (texels RGBA8), and its records (8
   ints each) */
int32_t lq_world_request(float cx, float cy, float cz, float extent, float room, int32_t cell);
int32_t lq_world_result(int32_t* width, int32_t* height, uint32_t* texels, int32_t capacity);
int32_t lq_world_records(int32_t* out, int32_t capacity);
int32_t lq_set_material(int32_t materialId, int32_t profile);
int32_t lq_commit(int32_t frame, double time, int32_t emitterCount, const float* emitters, int32_t boxCount, const float* boxes);
int32_t lq_clear(void);
/* (2026-11-18) everything back to a scene just entered: lq_clear's particles, and the wetness atlas (films, soaked,
   residue, rectangles), the ledger, the clocks, the AMPM worker's seed; lq_clear keeps the atlas */
int32_t lq_reset(void);
int32_t lq_get_stats(int32_t* counts, int32_t countCapacity, float* ms, int32_t msCapacity);
void* lq_get_debug_view(int32_t* width, int32_t* height);
int32_t lq_deposit_surface(int32_t meshId, float u0, float v0, float u1, float v1, float clearMicrometres, float turbidMicrometres);
void* lq_get_atlas(int32_t* width, int32_t* height, int32_t* encoding, int32_t* generation);
/* the liquid of each atlas texel's films: R8G8_UNORM, clear and turbid film's liquid type + 1 (x 255), 0 none; null: none */
void* lq_get_atlas_types(void);
int32_t lq_get_rects(int32_t* ids, float* st4, int32_t* uvSets, int32_t capacity);
/* P2: lights 0 - 3 for the liquid surface's shadow rays (12 floats each); the surface's two views (the second in second) */
int32_t lq_set_lights(const float* values, int32_t count);
void* lq_get_surface(void** second, int32_t* width, int32_t* height);

#ifdef __cplusplus
}
#endif

#endif
