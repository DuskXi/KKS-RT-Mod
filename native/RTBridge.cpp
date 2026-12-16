// KKS RT Bridge (native), milestone 3.
//
// Koikatsu Sunshine renders with Unity 2019.4 on D3D11, and D3D11 has no ray tracing API: the RT cores are reached through
// DXR (D3D12), Vulkan or OptiX only. This DLL runs next to the game's D3D11 device:
//   * it takes the game's ID3D11Device from any Unity texture (Texture.GetNativeTexturePtr -> GetDevice), so it needs no
//     Unity native-plugin registration (BepInEx loads it from its plugin folder);
//   * creates a D3D12 device on the same GPU (matched by adapter LUID) and checks the DXR tier;
//   * shares textures and a fence with the D3D11 device. Textures are created by D3D11 (NT shared handle) and opened by
//     D3D12: a D3D12 committed texture opened with ID3D11Device1::OpenSharedResource1 gave E_INVALIDARG on an RTX 4090;
//   * D3D11 -> D3D12 -> D3D11 per frame through the fence: all waits GPU-side; the CPU only waits (bounded) before
//     reusing a frame slot.
//
// Milestone 1: a spinning test triangle (device, DXR on the RT cores, sharing, sync, timing).
// Milestone 2: the characters. The C# side sends each character mesh (RTB_SetMesh: skinned meshes baked to the current
// pose, accessories once, then only their transforms). One bottom-level structure per mesh, all of them in one top
// level per frame; the preview window shows the game camera's view of them with ray-traced shadows.
// Milestone 3: ray-traced shadows in the game image. Per camera frame the C# side commits a snapshot (meshes, camera,
// light; RTB_CommitFrame, in the camera's onPreCull, after animation) and records two command-buffer events carrying
// the frame number: after the depth texture (EventTrace: copy the depth, rebuild the scene of that snapshot, trace one
// shadow ray per depth texel into a shared shadow mask) and in the key light's AfterScreenspaceMask (EventComposite: draw
// that mask into Unity's screen-space shadow mask, MIN or replace, with D3D11 state swapped out and back). Every
// character material reads Unity's mask, so all of them get the ray-traced shadows without a shader change.
// The snapshot is needed because Unity's render thread runs a frame behind the main thread: the scene the C# side is
// already sending for the next frame must not be the one this frame's depth is traced against.
// Badge: a small ray-traced crystal pyramid, tumbling, for the bottom-right corner (the mod is loaded, RT works).
//
// Nothing here may take the game down: every D3D call is checked, mesh data is validated before the GPU sees it, a
// failure switches the bridge to "failed" (the C# side stops issuing events) and releases the game's pending GPU waits,
// render-thread events run under SEH, CPU waits time out, and resources replaced while frames are in flight are only
// released once the GPU is past them.

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11_4.h>
#include <d3d12.h>
#include <dxgi1_6.h>
#include <wrl/client.h>

#include <algorithm>
#include <map>
#include <atomic>
#include <cmath>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <deque>
#include <memory>
#include <mutex>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "gen/RtShaders.h"   // g_RtShaders: the DXIL library built from RtShaders.hlsl
#include "gen/CompositeVS.h" // g_CompositeVS / g_CompositePS: D3D11 shaders built from Composite.hlsl
#include "gen/CompositePS.h"
#include "gen/AlphaPS.h"     // g_AlphaPS: copies a texture's alpha into the R8 textures the any-hit shader reads
#include "gen/RoomAOPS.h"    // g_RoomAOPS (0.6.3): multiplies the room's occlusion into the camera's image
#include "gen/SkinCS.h"      // g_SkinCS (0.9.0): GPU skinning of the characters' meshes (Skin.hlsl)
#include "gen/CopyPS.h"      // g_CopyPS (0.6.6): colour and lightmap copies for the ray tracing (Copy.hlsl)
#include "gen/Bc7CS.h"       // g_Bc7CS (2026-11-12): the BC7 encoder for card textures (Bc7.hlsl, TexCompress.h)
#include "Omm.h"             // 0.9.78: opacity micromaps (DXR 1.2): the cut-out geometry's bake
#include "Liquid.h"          // the liquid line: GPU particle liquid (Liquid.hlsl, docs/liquid), its own root signature
#include "MeshNormals.h"     // 0.10.71: smooth normals, the first ones of a mesh on worker threads
#include "ImageDecode.h"     // 2026-11-13: card images (PNG, JPEG) decoded by WIC on worker threads
// 2026-11-11: super resolution (Upscale.h): FidelityFX API headers (MIT, SDK v2.3.0, native/third_party/ffx)
#include "third_party/ffx/api/include/ffx_api.h"
#include "third_party/ffx/api/include/ffx_api_types.h"
#include "third_party/ffx/api/include/dx12/ffx_api_dx12.h"
#include "third_party/ffx/upscalers/include/ffx_upscale.h"
// 2026-11-11: DLSS super resolution through NVIDIA Streamline (MIT headers, SDK v2.14.16, native/third_party/streamline); the
// sl.* and nvngx_dlss DLLs are optional extras beside the bridge, loaded at run time (no import library)
#include "third_party/streamline/include/sl.h"
#include "third_party/streamline/include/sl_consts.h"
#include "third_party/streamline/include/sl_dlss.h"

#pragma comment(lib, "d3d12.lib")
#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dxgi.lib")

using Microsoft::WRL::ComPtr;

#define RTB_API extern "C" __declspec(dllexport)

// Unity's UnityRenderingEvent / UnityRenderingEventAndData (IUnityGraphics.h), __stdcall on Windows
typedef void(__stdcall* UnityRenderingEvent)(int eventId);
typedef void(__stdcall* UnityRenderingEventAndData)(int eventId, void* data);

namespace
{
    enum RenderEvent
    {
        EventInit = 1,
        EventFrame = 2,     // GL.IssuePluginEvent: preview + badge without a camera frame (title, menus)
        EventShutdown = 3,
        EventTrace = 10,    // camera AfterDepthTexture, data = frame number
        EventComposite = 11, // key light AfterScreenspaceMask, data = frame number
        EventRoomAO = 12     // 0.6.3: camera BeforeForwardAlpha, data = frame number
    };

    enum BridgeState
    {
        StateNone = 0,
        StateReady = 1,
        StateFailed = -1,
        StateShutDown = 2,
    };

    constexpr UINT FrameSlots = 3;
    constexpr DWORD MaxWaitMs = 2000;
    constexpr size_t MaxLogLines = 256;
    constexpr UINT64 TableAlignment = D3D12_RAYTRACING_SHADER_TABLE_BYTE_ALIGNMENT;       // 64
    constexpr UINT64 RecordSize = D3D12_SHADER_IDENTIFIER_SIZE_IN_BYTES;                   // 32
    constexpr UINT64 AsAlignment = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BYTE_ALIGNMENT; // 256
    constexpr UINT64 ConstantsSize = 9 * D3D12_CONSTANT_BUFFER_DATA_PLACEMENT_ALIGNMENT; // 2026-11-12: 2304 (the skin's tissue optics); 0.9.88: 2048 (16 lights)   // 1280 (0.6.1: the previous camera, 0.7.1: the room's
                                                                                          // lights, 0.8.8: the glow)
    // before the builds, before the dispatches, then after (0.8.2) the shadows, (0.8.4) the occlusion rays, the indirect
    // light's rays, the history, the filter, the preview
    // 0.9.1: + reflections, 0.9.2: + probes; 0.10.67: + 10 after the reflections, 11 after the air's light, 12 after lights 4 - 15;
    // 0.10.68: + 13 where the builds end (before the liquid)
    constexpr UINT TimestampsPerSlot = 14;
    // 0.9.2: the probe volume (RtShaders.hlsl: ProbeCounts, ProbeRaysPer, the tile sizes)
    constexpr UINT ProbeCount = 16 * 8 * 16, ProbeRaysPer = 64, ProbeTilesPerRow = 64;
    constexpr UINT ProbeIrradianceTile = 10, ProbeDistanceTile = 18;
    constexpr UINT CounterCount = 60; // 2026-12-15: 52 - 55 the light of the camera's place, 56 - 59 lights 0 - 3 reaching the camera
    constexpr UINT CounterCountBefore = 52;     // agree top-down, agree bottom-up, samples, 0.8.7: probes; 0.7.2: the room's indirect light
                                          // (r, g, b x 64, texels); 0.8.7: per light, the probes on the characters that see it;
                                          // 0.9.2: 16 - 31 per probe, lights 0 - 3: how much reaches it (x 255); 2026-11-12: 32 - 35
                                          // the characters' indirect light (r, g, b x 64, texels); 36 - 51 per probe the light
                                          // around on a surface facing the camera (r, g, b, covered: floats, ShadowRayGen)
    constexpr int MaxVertices = 4 * 1024 * 1024;
    constexpr int MaxIndices = 3 * 8 * 1024 * 1024;
    constexpr int SnapshotRing = 8;

    // the badge pyramid floats here, far below any map; it and the scene use different instance-mask bits anyway
    constexpr float BadgeCenter[3] = {0.0f, -20000.0f, 0.0f};
    constexpr UINT MaskScene = 0x01;
    constexpr UINT MaskBadge = 0x02;
    constexpr UINT MaskRoom = 0x04; // 0.6.1: the room (walls, floor, furniture): occlusion rays see it, key-light shadow rays do not
    // 0.8.1: the room's meshes that cast no shadow (Unity: shadow casting off) or glow (lamp shades, lit paper): the rays see
    // them (occlusion, bounces, preview), no light is blocked by them (a lamp's light inside its own shade, a window's
    // light through its paper)
    constexpr UINT MaskRoomLit = 0x08;
    // 0.8.5: the room's meshes that cast no shadow in Unity (the map turns it off on walls and beams): lamps inside the room
    // are blocked by them (beams shadow the lantern's light), lights outside the room are not (the map's window and sun
    // light reach the room through such walls, as in the game)
    constexpr UINT MaskRoomNoShadow = 0x20;
    // 0.8.6: the room's shell round the characters (floor, walls, ceiling, roof, the paper screens and doors in the walls;
    // the C# side finds it): lights casting no shadow in Unity (the map's sun) pass it and are blocked by what stands in the
    // room; lamps inside the room are blocked by it. Two bits: casting shadows in Unity or not, as MaskRoom / MaskRoomNoShadow
    constexpr UINT MaskRoomShell = 0x40;
    constexpr UINT MaskRoomShellNoShadow = 0x80;
    inline bool IsRoomMask(uint32_t mask)
    {
        return (mask & (MaskRoom | MaskRoomLit | MaskRoomNoShadow | MaskRoomShell | MaskRoomShellNoShadow)) != 0;
    }
    // 0.8.3: a character's mesh made only of see-through cards (hair, as a rule): shadow rays see it, the occlusion and
    // indirect light's rays leave it out altogether (not even its bounding boxes are walked) while they pass see-through parts
    constexpr UINT MaskSceneThin = 0x10;
    constexpr UINT BadgeSize = 192;
    constexpr float PyramidRadius = 0.95f; // PyramidRadius in RtShaders.hlsl

    // see-through parts (0.3.3): R8 copies of the materials' texture alpha, and per mesh its index and UV buffers
    constexpr UINT MaxAlphaTextures = 1024; // AlphaTextures[] in RtShaders.hlsl
    // MeshIndices[] / MeshUVs[] / MeshUV1s[] / MeshPositions[] / MeshPrevPositions[] in RtShaders.hlsl and Liquid.hlsl, and the
    // liquid's root signature ranges (kks_liquid system.rs): all five, in all three, the same size. 2026-11-14:
    // 1024 -> 4096. A 17-character map has up to 1304 meshes (a played route); with 833 room meshes holding slots only 191
    // of 489 character meshes had one, the rest without normals, alpha, colour or lightmap in the rays
    constexpr UINT MaxMeshSlots = 4096;
    constexpr UINT AlphaTextureMaxSize = 1024;
    constexpr UINT ColorTextureMaxSize = 256;  // 0.6.6: colour copies (what a ray sees of a surface: small is enough)
    constexpr UINT LightmapMaxSize = 1024;     // 0.6.6: lightmap copies
    constexpr UINT64 AlphaTextureIdleFrames = 900; // dropped when no frame used them for this long
    constexpr int MaxSurfaces = 64;
    constexpr uint32_t NoTexture = 0xFFFFFFFFu;
    constexpr UINT NoSlot = 0xFFFFFFFFu;
    constexpr int MaxRoomLights = 16; // 0.7.1: Lights[] in RtShaders.hlsl (4 float4 each); 0.9.88: 16 (was 8)
    constexpr UINT64 GIReservoirBytes = 48; // 0.10.15: GIReservoir in RtShaders.hlsl
    constexpr UINT64 DIReservoirBytes = 44; // 0.10.53: DIReservoir in RtShaders.hlsl
    constexpr UINT MaxEmitters = 256; // 0.10.21: glowing ranges listed as lights (EmitterRange in RtShaders.hlsl, 64 bytes)
    struct EmitterRangeCpu
    {
        float rows[12];
        uint32_t record, meshSlot, firstIndex, triangles;
    };
    static_assert(sizeof(EmitterRangeCpu) == 64, "EmitterRange is 64 bytes");
    constexpr UINT CloudMapWidth = 512, CloudMapRows = 256 + 256, CloudMapTexels = 512 * 256 + 256 * 256; // 0.10.18: the dispatch, the buffer

    // descriptor heap layout (shader visible): u0 preview, u1 badge, u2 shadow mask, t1 depth, then the alpha textures
    // (space1), the mesh index buffers (space2) and the mesh UV buffers (space3)
    // 0.6.6: indirect light (u9 the rays' result, u10-u11 its history, u12 after the blur), the colour and lightmap copies
    // share the texture slots with the alpha copies (one more view of the same range), uv1 per mesh slot
    constexpr UINT HeapOutput = 0, HeapBadge = 1, HeapMask = 2, HeapDepth = 3, HeapAORaw = 4, HeapAO = 5, HeapAOHistory = 6, HeapRoomAO = 8,
                   HeapGIRaw = 9, HeapGIHistory = 10, HeapGIOut = 12, HeapLightMask = 13,
                   HeapReflRaw = 14, HeapReflHistory = 15, HeapReflOut = 17,                 // 0.9.1: reflections u14 - u17
                   HeapProbeRays = 18, HeapProbeIrradiance = 19, HeapProbeDistance = 20, HeapProbeState = 21, // 0.9.2: probes u18 - u21
                   HeapLightRaw = 22, HeapLightHistory = 23, // 0.9.67: the lights' visibility before the history, its history x2: u22 - u24
                   HeapFogHistory = 25, HeapFogOut = 27,     // 0.10.13: the air's light (volumetric): its history x2, the result: u25 - u27
                   HeapTextures = 28,
                   HeapMeshIndices = HeapTextures + MaxAlphaTextures, HeapMeshUVs = HeapMeshIndices + MaxMeshSlots,
                   HeapMeshUV1s = HeapMeshUVs + MaxMeshSlots, HeapMeshPositions = HeapMeshUV1s + MaxMeshSlots,
                   HeapProbeViews = HeapMeshPositions + MaxMeshSlots, // 0.7.1: the room meshes' positions (space7), for the hit's normal
                   HeapManyLight = HeapProbeViews + 2, // 0.10.18: the probes' irradiance and distance copies, read filtered (t0 / t1 space8)
                   HeapMotion = HeapManyLight + 3, // 0.10.29: lights 4 - 15 direct: history x2, the result (u0 - u2 space9)
                   // 0.10.42: where each half-size texel's surface was last frame (u0 space10), the meshes' last positions (t0 space10)
                   HeapMeshPrevPositions = HeapMotion + 1,
                   // 0.10.43: the characters' smooth normals per half-size texel (u2 space10; u1 there is the skin line's)
                   HeapSurfaceNormals = HeapMeshPrevPositions + MaxMeshSlots,
                   HeapSkinTrans = HeapSurfaceNormals + 1, // stage 2 (the skin line): the light through thin skin (u1 space10)
                   // stage 2: the characters' smoothness per pixel, as their own shaders work it out (t0 space11)
                   HeapCharacterSmoothness = HeapSkinTrans + 1,
                   // the liquid line's own slots (Liquid.h HeapSlots: debug points, the wetness atlas), after the table's last
                   // entry: merged after the skin line, HeapCharacterSmoothness + 1 (skin-liquid integration, 2026-11-03)
                   HeapLiquid = HeapCharacterSmoothness + 1,
                   // 2026-11-11: super resolution's motion vectors from the rays' own motion (u3 space10, ScreenMotionRayGen)
                   HeapScreenMotion = HeapLiquid + liquid::HeapSlots,
                   // 2026-12-13 (the skin line): the skin's light scattered under it, traced (u4 - u6 space10: the result, its history x2)
                   HeapSkinScatter = HeapScreenMotion + 1,
                   HeapCount = HeapSkinScatter + 3;

    // ---- state shared with the main thread (C# polls it)

    std::mutex g_textMutex;
    std::deque<std::string> g_log;
    std::string g_info = "not initialised";
    std::atomic<int> g_state{StateNone};
    std::atomic<void*> g_unityTexture{nullptr};
    std::atomic<void*> g_outputSrv{nullptr};
    std::atomic<void*> g_badgeSrv{nullptr};
    std::atomic<int> g_requestedWidth{640};
    std::atomic<int> g_requestedHeight{360};
    std::atomic<int> g_width{0};
    std::atomic<int> g_height{0};
    std::atomic<float> g_time{0.0f};
    std::atomic<float> g_gpuMs{-1.0f};
    std::atomic<float> g_buildMs{-1.0f};
    // shadows, occlusion, 0.9.2 probes, indirect, 0.9.1 reflections, history, filter, preview
    std::atomic<float> g_passMs[8] = {{-1.0f}, {-1.0f}, {-1.0f}, {-1.0f}, {-1.0f}, {-1.0f}, {-1.0f}, {-1.0f}};
    // 0.10.67 (the performance probe): every step on its own: builds, (0.10.68) liquid, shadows, occlusion, probes, indirect,
    // reflections, the air's light (or the reference), lights 4 - 15 with ReSTIR DI, the skin's light through, history, filter, preview
    constexpr int StepCount = 13;
    std::atomic<float> g_stepMs[StepCount] = {{-1.0f}, {-1.0f}, {-1.0f}, {-1.0f}, {-1.0f}, {-1.0f}, {-1.0f}, {-1.0f}, {-1.0f}, {-1.0f}, {-1.0f}, {-1.0f}, {-1.0f}};
    // 0.10.71 (probe v3): the render thread's CPU time in the bridge's frame / trace events, by part (RTB_GetRenderThreadMs):
    // summed and the largest since the last read. Unity's GPU timer slot 1 showed 0.8 - 1.45 s on the first frame of each new
    // map while the bridge's own GPU timers said under 2 ms: the render thread was busy in the event and the GPU waited
    enum RenderPart
    {
        PartEvent,     // the whole event
        PartMeshReads, // meshes Unity keeps only on the GPU: copies issued, finished ones read
        PartCopies,    // alpha, colour, glow and lightmap copies of new textures
        PartSkinning,  // GPU skinning recorded
        PartMeshes,    // meshes brought up to date (uploads, normals, bottom-level builds recorded)
        PartCount
    };
    std::mutex g_partMutex;
    double g_partSum[PartCount] = {}, g_partMax[PartCount] = {};
    int g_partEvents = 0;
    double g_partNow[PartCount] = {}; // this event's (render thread only)
    // 2026-11-14 (a live test: a 1.3 s render-thread event at every map entry, the first frame of each new bridge, outside
    // every part above): marks through the event, logged by stage when the event takes over 200 ms (render thread only)
    std::vector<std::pair<const char*, double>> g_eventMarks;
    std::atomic<bool> g_rebuildScreenTargets{false}; // 2026-12-11: RTB_RebuildScreenTargets (the keep-path hang, a measurement)
    double NowMs(); // below
    void StageMark(const char* name)
    {
        if (g_eventMarks.size() < 64)
            g_eventMarks.emplace_back(name, NowMs());
    }
    std::atomic<int> g_deferredMeshes{0}, g_deferredCopies{0}, g_normalsQueued{0}, g_readsInFlight{0};

    double NowMs()
    {
        return std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now().time_since_epoch()).count();
    }

    // 0.10.71: new work (copies of new textures, the first build of a new mesh) a frame may spend on the render thread
    // (RTB_SetNewWorkBudget, default 8 ms); what does not fit waits for the next frames, so a new map comes in over a few
    // frames instead of stopping one. At least one piece of new work a frame always goes through.
    std::atomic<float> g_newWorkBudgetMs{8.0f};
    // 2026-12-12 (the keep-path hang: every one of them on the first frames after a kept map change, the camera there and no mesh
    // of the new map built yet): what such a frame traces. 2 (the default) nothing but the badge: no mesh, no occluder; 0 the
    // milestone 1 test triangle with whatever record the frame slot's buffer held from its last scene, as before: it hangs the GPU
    // (kept to set off a hang on purpose: the hang probe's test); 1 the triangle with an empty record of its own (a measurement)
    std::atomic<int> g_emptyScene{2};
    struct NewWorkBudget
    {
        double spentMs = 0.0, limitMs = 8.0;
        int done = 0, deferredMeshes = 0, deferredCopies = 0;
        bool Allow() const { return done == 0 || spentMs < limitMs; }
    };
    // 0.10.67: the memory ledger (RTB_GetMemoryLedger): what the bridge's resources take, by module, counted on the render
    // thread every two seconds from the resources themselves (no bookkeeping at each creation to fall out of step)
    enum LedgerCategory
    {
        LedgerRtFull,      // full-size targets: depth, shadow mask, the lights' visibility and its history
        LedgerRtHalf,      // half-size targets: occlusion, indirect, reflections, the air, lights 4 - 15, motion, normals
        LedgerReservoirs,  // ReSTIR GI / DI reservoirs
        LedgerSkin,        // the skin line's (the light through skin, its smoothness copy)
        LedgerFixed,       // probes, clouds, preview, badge, test geometry, counters
        LedgerAs,          // acceleration structures: each mesh's bottom level and its scratch, the top level
        LedgerOmm,         // opacity micromaps
        LedgerSkinning,    // GPU skinning: rest pose, influences, bone slots, posed and last positions
        LedgerTexCopies,   // the texture copies the rays read (alpha, colour, lightmaps)
        LedgerLeakedViews, // D3D11 views kept after a resize (and the textures they hold)
        LedgerGarbage,     // released, waiting for the GPU to pass them
        LedgerLiquid,      // the liquid line's (RTB_TrackMemory)
        LedgerSystem,      // upload / readback buffers: system memory, not video memory
        LedgerCount
    };
    std::mutex g_ledgerMutex;
    double g_ledgerMb[LedgerCount] = {};
    int g_ledgerCounts[4] = {}; // meshes, texture copies, leaked views, garbage resources
    ULONGLONG g_ledgerAt = 0;   // GetTickCount64 of the last count (0: none yet)
    std::atomic<long long> g_ledgerExternal[LedgerCount] = {}; // RTB_TrackMemory: bytes other modules report
    std::atomic<unsigned long long> g_frames{0};
    std::atomic<int> g_statMeshes{0};
    std::atomic<int> g_statTriangles{0};
    std::atomic<int> g_statBuilds{0};
    std::atomic<bool> g_previewWanted{true};
    std::atomic<bool> g_previewMask{false}; // the preview shows the traced shadow mask instead of the coloured scene
    std::atomic<bool> g_previewLit{false};  // 0.8.2: the preview shows the rays' world lit by unified lighting
    std::atomic<int> g_compositeMode{0}; // 0 MIN, 1 replace, 2 no shadows (the mask cleared to lit)
    std::atomic<int> g_rowsOverride{-1}; // 0.9.88 debug: -1 the bridge decides, 0 top-down, 1 bottom-up
    std::atomic<int> g_bottomUp{-1};
    // 0.9.94: the last row order decided (kept through RTB_ResetShadowOrientation): what the rays read the depth by while the
    // new scene's evidence is not clear. Undecided used to mean top-down: KKS's depth is bottom-up, and in the camp's room
    // (as tall above the camera as below it at its walls) the two readings stayed under 3 : 1 for good: every pixel was
    // lit as the point mirrored across the camera's height, the ceiling as a point under the floor (a white band of sky)
    std::atomic<int> g_lastRows{-1};

    int EffectiveRows()
    {
        const int forced = g_rowsOverride.load();
        if (forced >= 0)
            return forced;
        const int decided = g_bottomUp.load();
        if (decided >= 0)
            return decided;
        const int last = g_lastRows.load();
        return last >= 0 ? last : 0;
    }     // depth row order: -1 not decided yet (top-down assumed), 0 top-down, 1 bottom-up
    std::atomic<unsigned> g_agreeTopDown{0}, g_agreeBottomUp{0}, g_agreeSamples{0};
    // bumped by RTB_ResetShadowOrientation: counters recorded before it (still in flight then) are ignored when read back
    std::atomic<unsigned> g_orientationGeneration{0};
    std::atomic<int> g_lastTracedFrame{-1};
    std::atomic<int> g_composites{0};
    std::atomic<unsigned> g_shadowTraces{0}; // camera frames whose shadow mask was traced
    // 0.6.0: ray-traced ambient occlusion (RTB_SetAOParams / RTB_GetAOView)
    std::atomic<bool> g_aoEnabled{true};
    std::atomic<unsigned> g_aoTraces{0};       // camera frames whose occlusion was traced
    std::atomic<void*> g_aoSrv{nullptr};       // the D3D11 view Unity reads it through, with its size
    std::atomic<int> g_aoWidth{0}, g_aoHeight{0};
    // 0.6.3: the room's occlusion, multiplied into the camera's image before transparent objects (RTB_SetRoomAO)
    std::atomic<int> g_lastAOFrame{-1};
    std::atomic<float> g_roomAOStrength{0.6f};
    std::atomic<float> g_roomShadowStrength{0.5f}; // 0.6.4: the characters' shadow on the room (RTB_SetRoomShadow)
    std::atomic<bool> g_roomTargetLogged{false};
    // 0.6.6: ray-traced indirect light (RTB_SetGIParams / RTB_GetGIView)
    std::atomic<unsigned> g_giTraces{0};
    std::atomic<void*> g_giSrv{nullptr};
    // 0.9.1: ray-traced reflections (RTB_SetReflections / RTB_GetReflectionView)
    std::atomic<void*> g_reflSrv{nullptr};
    std::atomic<int> g_reflWidth{0}, g_reflHeight{0};
    std::atomic<bool> g_reflEnabled{true};
    std::atomic<int> g_debugView{0}; // 0.9.47: RTB_SetDebugView (the shaders' _KKSU_RoomDebug.x)
    float g_reflection[4] = {1.0f, 0.15f, 1.0f, 12.0f}; // g_sceneMutex: on, least smoothness traced, the sky seen, most frames
    float g_water[4][5] = {};                              // 0.9.4, g_sceneMutex: min x, min z, max x, max z, height
    int g_waterCount = 0;                                  // g_sceneMutex
    float g_waterSmoothness = 0.97f;                       // g_sceneMutex
    float g_waterWind = 0.0f;                              // g_sceneMutex; 2026-12-13: > 0 the sea's roughness by each pixel's footprint
    float g_waterWave[4] = {0.0f, 0.8f, 0.6f, 0.0f};       // g_sceneMutex; 2026-12-13: time, the wind's direction (RTB_SetWaterWave)
    // 0.9.2: the probe volume (RTB_SetProbeVolume): on, its first cell, spacing, hysteresis
    bool g_probesOn = false;                            // g_sceneMutex
    bool g_probesThird = false;                         // g_sceneMutex, 0.10.32: the probes from the third bounce
    int g_probeBase[3] = {0, 0, 0};                     // g_sceneMutex
    float g_probeSpacing = 1.25f, g_probeHysteresis = 0.97f; // g_sceneMutex
    uint32_t g_probeRandom = 0x9E3779B9u;                // render thread
    std::atomic<int> g_giWidth{0}, g_giHeight{0};
    std::atomic<unsigned> g_colorCopies{0}, g_lightmapCopies{0}, g_copyFailures{0};
    std::atomic<unsigned> g_roomComposites{0};
    // 0.8.0: unified ray-traced lighting (RTB_SetUnified): the main lights' visibility per pixel (RTB_GetLightMaskView), and
    // what rays see of every surface: one reflectance for all for now, lit by the lights and the bounces only
    std::atomic<void*> g_lightMaskSrv{nullptr};
    std::atomic<int> g_lightMaskWidth{0}, g_lightMaskHeight{0};
    bool g_unified = false;          // g_sceneMutex
    std::atomic<bool> g_giThroughAlpha{true}; // 0.8.3: indirect-light rays pass see-through geometry (RTB_SetGIThroughAlpha)
    float g_unifiedAlbedo = 0.6f;    // g_sceneMutex
    float g_unifiedExposure = 1.0f;  // g_sceneMutex, 0.8.1 (the preview)
    float g_keyOnRoom = 0.0f;        // g_sceneMutex, 0.8.1: how much the key light (light 0, blocked by characters only) lights surfaces
    float g_bounceMaterial[2] = {0.0f, 1.0f}; // g_sceneMutex, 0.8.5: 1 = the room's own colours for the bounces, their scale
    // 0.8.7: geometric light rules. What blocks the key light's shadow-mask ray (0: characters only, the camera's studio
    // light; else instance-mask bits: a light of the map such as the main game's sun), and the points on the characters
    // from which each light's reach is traced (RTB_SetLightProbes / RTB_GetLightReach)
    int g_keyBlockers = 0;           // g_sceneMutex
    float g_emissionStrength = 1.0f; // g_sceneMutex, 0.8.8: glowing surfaces light their surroundings (RTB_SetEmissionStrength)
    bool g_lampGlassGlowOnly = true; // g_sceneMutex, 0.10.34: a lamp's own glass does not light the room in the bounces
    bool g_glossyBounce = true;      // g_sceneMutex, 2026-11-13: the bounces' hits reflect the lamp they sample with their highlight too
    float g_probes[4][3] = {};       // g_sceneMutex
    int g_probeCount = 0;            // g_sceneMutex
    std::atomic<float> g_lightReach[8] = {{-1.0f}, {-1.0f}, {-1.0f}, {-1.0f}, {-1.0f}, {-1.0f}, {-1.0f}, {-1.0f}};
    std::atomic<float> g_probeReach[16] = {}; // 0.9.2: per probe, lights 0 - 3 (0..1)
    std::atomic<bool> g_compositeTargetLogged{false};

    void Log(const char* format, ...)
    {
        char buffer[1024];
        va_list args;
        va_start(args, format);
        vsnprintf(buffer, sizeof(buffer), format, args);
        va_end(args);
        std::lock_guard<std::mutex> lock(g_textMutex);
        if (g_log.size() >= MaxLogLines)
            g_log.pop_front();
        g_log.emplace_back(buffer);
    }

    // 2026-11-12: a material texture's native pointer from Unity, as a D3D11 resource. For a texture Unity made itself that is
    // the texture; for an external one (Texture2D.CreateExternalTexture over a shader view: the compressed card textures,
    // Perf/CardTextureCompression.cs) Unity may hand out the view it was given: the resource behind the view then
    ComPtr<ID3D11Resource> UnityResource(void* pointer)
    {
        ComPtr<ID3D11Resource> resource;
        if (!pointer)
            return resource;
        auto* unknown = static_cast<IUnknown*>(pointer);
        ComPtr<ID3D11ShaderResourceView> view;
        if (SUCCEEDED(unknown->QueryInterface(IID_PPV_ARGS(&view))))
        {
            view->GetResource(&resource);
            return resource;
        }
        unknown->QueryInterface(IID_PPV_ARGS(&resource));
        return resource;
    }

    void SetInfo(const std::string& info)
    {
        std::lock_guard<std::mutex> lock(g_textMutex);
        g_info = info;
    }

    std::string Utf8(const wchar_t* text)
    {
        int length = WideCharToMultiByte(CP_UTF8, 0, text, -1, nullptr, 0, nullptr, nullptr);
        if (length <= 1)
            return std::string();
        std::string result(static_cast<size_t>(length - 1), '\0');
        WideCharToMultiByte(CP_UTF8, 0, text, -1, &result[0], length, nullptr, nullptr);
        return result;
    }

    UINT64 Align(UINT64 value, UINT64 alignment)
    {
        return (value + alignment - 1) / alignment * alignment;
    }

#define CHECK(expr)                                                                                       \
    do                                                                                                    \
    {                                                                                                     \
        HRESULT hrCheck = (expr);                                                                         \
        if (FAILED(hrCheck))                                                                              \
        {                                                                                                 \
            Log("%s failed: 0x%08X (%s:%d)", #expr, static_cast<unsigned>(hrCheck), __FILE__, __LINE__); \
            return false;                                                                                 \
        }                                                                                                 \
    } while (0)

    // ---- the scene as the C# side describes it (main thread writes, render thread reads; g_sceneMutex). Vertex and
    // index arrays are immutable once published (shared_ptr to const): a snapshot keeps the versions it was taken with.

    // a submesh: a range of the mesh's index list and the material it is drawn with (RTB_SetMeshSurfaces)
    struct Surface
    {
        uint32_t firstIndex = 0;
        uint32_t indexCount = 0;
        int material = 0; // 0 = none (opaque)
    };

    // 0.9.0: GPU skinning. A skinned mesh's skin (RTB_SetSkin): per vertex four 16-bit bone slots and four weights (6 uints,
    // the layout Skin.hlsl reads), per slot its bindpose rows and its bone's index in the character's palette (16 uints)
    struct SkinData
    {
        std::vector<uint32_t> influences;
        std::vector<uint32_t> slots;
        uint32_t vertexCount = 0;
        uint32_t slotCount = 0;
        uint32_t maxBone = 0; // the highest palette index a slot names
    };

    // 2026-11-11: blend shapes on the GPU (RTB_SetMorphs): per vertex its range of entries (offsets, vertexCount + 1), per entry
    // the shape frame it belongs to and its deltas (position, normal: 7 uints, the layout Skin.hlsl reads); the weights per
    // shape frame each frame (RTB_SetMorphWeights). Applied to the rest pose before the bones, as Unity does
    struct MorphData
    {
        std::vector<uint32_t> offsets;
        std::vector<uint32_t> entries;
        uint32_t vertexCount = 0;
        uint32_t shapeCount = 0;
    };

    // 0.9.0: a character's bones this frame (RTB_SetPalette): world matrices, 3 rows of 4 floats each
    struct Palette
    {
        std::shared_ptr<const std::vector<float>> matrices;
        uint64_t version = 0;
    };

    struct SceneMesh
    {
        std::shared_ptr<const std::vector<float>> vertices; // x y z per vertex, in the mesh's own space
        std::shared_ptr<const std::vector<uint32_t>> indices;
        uint32_t maxIndex = 0;
        float transform[12] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0}; // row-major 3x4, mesh space -> world
        uint64_t vertexVersion = 0;
        uint64_t indexVersion = 0;
        // 0.3.3: uv0 per vertex and the submeshes; without them the mesh is one opaque geometry
        std::shared_ptr<const std::vector<float>> uvs;
        std::shared_ptr<const std::vector<Surface>> surfaces;
        uint64_t uvVersion = 0;
        uint32_t mask = MaskScene; // 0.6.1: MaskRoom for the room's meshes (RTB_SetMeshKind)
        // 0.6.6: the lightmap coordinates (uv1; none: uv0 is used, as Unity does) and which lightmap, with its
        // lightmapScaleOffset (RTB_SetMeshUV1 / RTB_SetMeshLightmap)
        std::shared_ptr<const std::vector<float>> uv1s;
        uint64_t uv1Version = 0;
        int lightmap = -1;
        float lightmapST[4] = {1, 1, 0, 0};
        int layer = 0; // 0.7.1: the renderer's Unity layer (which room lights reach it), RTB_SetMeshLayer
        // 0.9.0: posed on the GPU from this skin and the palette (its vertices are then the rest pose, mesh space)
        std::shared_ptr<const SkinData> skin;
        uint64_t skinVersion = 0;
        int palette = 0;
        // 2026-11-11: its blend shapes (GPU) and their weights this frame
        std::shared_ptr<const MorphData> morphs;
        uint64_t morphVersion = 0;
        std::shared_ptr<const std::vector<float>> morphWeights;
        uint64_t morphWeightsVersion = 0;
    };

    // 0.6.3: a mesh to read from Unity's own D3D11 buffers (RTB_SetMeshFromGpu): its position (offset, format 0 float3 /
    // 1 half3) in a vertex of the given stride, its index format, its triangle submeshes (first index, count, base vertex)
    struct GpuMeshRead
    {
        int id = 0;
        ComPtr<ID3D11Buffer> vertices, indices;
        UINT stride = 0, positionOffset = 0, positionFormat = 0, vertexCount = 0;
        bool index32 = false;
        std::vector<uint32_t> starts, counts;
        std::vector<int> bases;
        float transform[12] = {};
        // 0.6.6: uv0 and uv1 (each in its own buffer / stream; format 0 float2, 1 half2, -1 none) and the submeshes' materials
        ComPtr<ID3D11Buffer> uvBuffers[2];
        UINT uvStrides[2] = {}, uvOffsets[2] = {};
        int uvFormats[2] = {-1, -1};
        std::vector<int> materials;
        uint64_t sequence = 0; // 0.10.71: the newest read of a mesh wins (reads finish frames later now)
        int retries = 0;       // 2026-11-12: read again after positions that were no mesh (ReadGpuMesh's plausibility)
        uint64_t notBefore = 0; // the frame from which it may be copied again
    };
    std::atomic<unsigned> g_gpuReadsImplausible{0}; // 2026-11-12
    std::mutex g_gpuReadMutex;
    std::vector<GpuMeshRead> g_gpuReads;
    std::unordered_set<int> g_gpuReadCancelled; // removed while waiting (g_sceneMutex)
    std::atomic<unsigned> g_gpuReadsDone{0}, g_gpuReadsFailed{0};
    // 0.10.71: each mesh's newest read (g_gpuReadMutex): an older one finishing later is dropped
    std::unordered_map<int, uint64_t> g_gpuReadLatest;
    uint64_t g_gpuReadSequence = 0;

    // 2026-11-13 (managed/Geometry/UnreadableMeshes.cs): a Unity buffer read back whole for C# - a mesh the game loaded without
    // a CPU copy (a character's clothes, an accessory) made readable once. The room meshes' read-back (ProcessGpuMeshReads:
    // IssueStaging, then TryReadStaging in a later frame, on the render thread, never waiting); the bytes wait for C# to take
    // them (RTB_ReadBufferTake)
    struct RawBufferRead
    {
        ComPtr<ID3D11Buffer> buffer, staging;
        std::vector<uint8_t> bytes;
        int state = 0; // 0 asked, 1 copying, 2 read, -1 failed
    };
    std::mutex g_rawReadMutex;
    std::unordered_map<int, RawBufferRead> g_rawReads;
    int g_rawReadNext = 0;

    // 0.10.71: a read in flight: Unity's buffers copied into staging ones (vertices, indices, uv0, uv1), read in a later
    // frame without waiting for the GPU
    struct GpuReadInFlight
    {
        GpuMeshRead request;
        ComPtr<ID3D11Buffer> staging[4];
        std::vector<uint8_t> bytes[4];
        bool got[4] = {};
    };

    // a material as far as shadows care (RTB_SetMaterial): whether and how its main texture's alpha cuts it
    struct SceneMaterial
    {
        ComPtr<ID3D11Resource> texture; // Unity's texture, our own reference (released on the render thread)
        uint64_t textureKey = 0;        // identity of the texture's content (C#: instance id and update count)
        float cutoff = 0.5f;
        float alphaScale = 1.0f;
        float st[4] = {1.0f, 1.0f, 0.0f, 0.0f};
        bool alphaTest = false;
        // how the alpha copy is made (Alpha.hlsl): 0 the texture's alpha, 1 Koikatsu's body mask (params = _alpha_a, _alpha_b)
        int alphaSource = 0;
        float params[2] = {0.0f, 0.0f};
        // 0.6.6: a room material: its colour (main texture copy times tint) is what rays see (RTB_SetRoomMaterial)
        bool color = false;
        float tint[4] = {1.0f, 1.0f, 1.0f, 1.0f};
        // 0.8.6: a character material's colour for the bounces (RTB_SetMaterialColor): its main texture times Koikatsu's
        // colour-mask blend, baked into a colour copy (Copy.hlsl mode 3). colorParams: _Color, _Color2, _Color3, the main
        // texture's ST, the mask's ST
        bool characterColor = false;
        ComPtr<ID3D11Resource> colorSource, colorMask;
        uint64_t colorKey = 0;
        float colorParams[20] = {1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 1, 1, 0, 0};
        // 0.8.8: what the surface gives off (Standard's emission, RTB_SetMaterialEmission): colour in the game's space, times
        // the emission map's copy where there is one
        // 0.9.1: the surface for reflections and the light it lets through (RTB_SetMaterialSurface)
        float smoothness = 0.0f, metallic = 0.0f, transmission = 0.0f;
        // 0.9.45: the material's parts (RTB_SetMaterialParts): 12 floats each (texture rect, colour range, optics)
        std::vector<float> parts;
        bool hasEmission = false;
        float glowLightShare = 1.0f; // 2026-12-13: of its glow, the share that lights the scene (the rest only seen)
        ComPtr<ID3D11Resource> emissionSource;
        uint64_t emissionKey = 0;
        float emission[3] = {0.0f, 0.0f, 0.0f};
    };

    // 0.6.6: one of the scene's lightmaps (LightmapSettings.lightmaps[index].lightmapColor) and how it is encoded:
    // 0 HDR as stored, 1 RGBM (rgb * x * a^y)
    struct SceneLightmap
    {
        ComPtr<ID3D11Resource> texture;
        uint64_t key = 0;
        int encoding = 0;
        float decode[2] = {1.0f, 1.0f};
    };

    // GeometryRecord in RtShaders.hlsl (112 bytes; 0.6.6 added what a ray sees of the surface, 0.8.8 its glow, 0.9.1 its
    // smoothness and the light it lets through)
    struct GeometryRecord
    {
        uint32_t texture;
        uint32_t meshSlot;
        uint32_t firstIndex;
        float cutoff;
        float alphaScale;
        uint32_t colorTexture; // texture slot of the colour copy, NoTexture = none
        uint32_t lightmap;     // texture slot of the lightmap copy, NoTexture = none
        uint32_t kind;         // bit 0 the room's, bit 1 the mesh has uv1, bit 2 positions (0.7.1), bits 8-12 the Unity layer
        float st[4];
        float tint[4];
        float lightmapST[4];
        uint32_t emissionTexture; // 0.8.8: texture slot of the emission map's copy, NoTexture = none
        float emission[3];        // 0.8.8: what it gives off (0: nothing)
        float smoothness;         // 0.9.1
        float metallic;
        float transmission;       // 0.9.1: the light it lets through (0 none)
        uint32_t flags;
        float prevRows[12];       // 0.10.42: its transform last frame (rows of the 3x4; kind bit 4: MeshPrevPositions holds its last positions)
        float nowRows[12];        // 0.10.48: its transform this frame (the shadows' terminator offset reads its vertices outside a hit shader)
        float glowLightShare = 1.0f; // 2026-12-13: the share of its glow that lights the scene (RTB_SetMaterialLightShare); seen whole
        float pad[3] = {0.0f, 0.0f, 0.0f};
    };
    static_assert(sizeof(GeometryRecord) == 224, "GeometryRecord must match the HLSL struct");

    struct Camera
    {
        float position[3] = {0, 1, -2};
        float invViewProj[16] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1}; // OpenGL clip space
        float invGpuViewProj[16] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1}; // GPU (D3D) clip space
        float light[3] = {0.3f, 0.8f, -0.5f};
        // 2026-11-13: super resolution's sub-pixel jitter in the matrices above (screen UV, y up; 0 without), RTB_SetCameraJitter:
        // the motion vectors take it back out (the upscalers want the surfaces' own motion)
        float jitter[2] = {0.0f, 0.0f};
        bool valid = false;
    };

    struct Snapshot
    {
        int frame = -1;
        std::vector<std::pair<int, SceneMesh>> meshes;
        Camera camera;
        std::unordered_map<int, Palette> palettes; // 0.9.0
    };

    std::mutex g_sceneMutex;
    std::unordered_map<int, SceneMesh> g_scene;
    std::unordered_map<int, Palette> g_palettes; // 0.9.0, by palette id (a character)
    uint64_t g_paletteVersion = 0;               // g_sceneMutex
    std::unordered_map<int, SceneMaterial> g_materials;
    std::unordered_map<int, SceneLightmap> g_lightmaps; // 0.6.6, by lightmap index
    // Unity textures the main thread let go of: the last release happens on the render thread, next to the game's own
    // D3D11 work, never from the main thread while the render thread uses the device
    std::vector<ComPtr<ID3D11Resource>> g_texturesToRelease;
    std::atomic<int> g_statAlphaTextures{0}, g_statAlphaSurfaces{0}, g_statAlphaFailed{0};
    std::atomic<bool> g_thinCards{false}; // 0.10.78: whether meshes of see-through cards are left out of the soft rays
    std::mutex g_thinMutex;          // 0.10.77
    std::vector<int> g_thinMeshes;   // 0.10.77: the meshes taken as see-through cards in the last scene built
    // 0.9.78: opacity micromaps (RTB_SetOpacityMicromaps; used where the device has DXR 1.2)
    std::atomic<bool> g_ommEnabled{true};
    std::atomic<bool> g_noRefit{false}; // 2026-11-12: RTB_SetDebugNoRefit
    std::atomic<uint64_t> g_badTransforms{0}; // 2026-11-12: instances left out for a transform not finite or not invertible
    // 2026-11-12 (the studio's GPU hangs, found at a frame's first rays after a scene came in): the meshes that entered the top
    // level in the last frames, logged with the device's removal (and asked for by the plugin, RTB_GetRecentEntered, to name
    // them): flags 1 room, 2 skinned, 4 cut-out, 8 lets light through, 16 micromaps, 32 read from the GPU
    struct EnteredMesh
    {
        int id;
        uint32_t triangles;
        uint32_t flags;
        uint32_t frame;
    };
    std::mutex g_enteredMutex;
    std::vector<EnteredMesh> g_entered;          // the last ones in, newest last (at most 256)
    std::unordered_set<int> g_instancedBefore;   // ids instanced in the frame before (render thread only)
    // 2026-11-11 (foliage LOD, switchable, in Studio too): cut-out room geometry (leaves, plants, fences) farther
    // than this from the camera is met by its micromaps alone (forced 2-state: each micro-triangle opaque or transparent by
    // its centre, no any-hit shader, so no light through the leaves there either); nearer, exactly as before
    std::atomic<bool> g_foliageLod{false};
    // 2026-11-11 (M1, docs/release/光追并行设计.md step 0): a measurement only - Unity does not wait for the frame's rays (it reads
    // them half-made): does the D3D11 queue then really run beside the D3D12 one on the GPU, or are they time-sliced?
    std::atomic<bool> g_skipTraceWait{false};
    // 2026-11-11 (measurement): extra render-thread time in the trace event (spun): whether the render thread is the frame's limit
    std::atomic<float> g_debugTraceDelayMs{0.0f};
    // 2026-11-11 (M1): the indirect light's new rays every other frame, in tiles turning each frame (RTB_SetGIInterleave)
    std::atomic<bool> g_giInterleave{false};
    std::atomic<float> g_foliageLodDistance{15.0f};
    std::atomic<int> g_foliageLodFar{0}, g_foliageLodNear{0}; // last frame's instances each way (the log)
    // 0.9.83: the brightest a ray brings back (RTB_SetRayClamp; 16 outdoors and at night, more in a room scaled up)
    std::atomic<float> g_rayClamp{16.0f};
    // 0.9.85: the factor the lights' histories are scaled by on the next frame (RTB_ScaleLightHistory), then 1 again
    std::atomic<float> g_historyScale{1.0f};
    // 0.9.87: the lights' histories dropped on the next frame (RTB_ResetLightHistory: a new map, its old light meaningless)
    std::atomic<bool> g_historyReset{false};
    // 2026-11-17 (the standalone renderer line): the frame number the rays' random numbers follow
    // (aoFrame, AOParams.w) set once on the next traced frame, with that frame's histories dropped (RTB_SetRayFrame; -1 none)
    std::atomic<long long> g_rayFramePending{-1};
    std::atomic<int> g_statSkinned{0}, g_statRefits{0}; // 0.9.0: meshes posed on the GPU / bottom levels refitted, last frame
    // 0.9.54: the meshes the rays see with and without normals for their hits (room with / without, characters with /
    // without) and the ids without, last traced frame (RTB_GetNormalStats: missing normals found by a check)
    std::mutex g_normalMutex;
    int g_normalStats[4] = {};
    // 2026-11-14: mesh descriptor slot rewrites since the last log, by reason (0-6 CPU-posed, 7-13 skinned; render thread)
    long long g_slotRewrites[14] = {};
    std::vector<int> g_missingNormals;
    // 0.9.56: memory (seen: the game's memory climbs from under 32 GB to the limit over a run): the adapter for its
    // video / system memory use, and the render thread's counts (resources waiting for release, meshes, texture copies)
    std::mutex g_memoryMutex;
    ComPtr<IDXGIAdapter3> g_memoryAdapter;
    // 2026-11-13 (VRAM line): the adapter object behind Unity's own D3D11 device, beside g_memoryAdapter (ours, from a new DXGI
    // factory). On 11-13 the two did not agree with Windows' per-process counter: g_memoryAdapter's CurrentUsage swung 3.4 -
    // 12.6 GB within seconds while the counter held the game at 16 - 17.7 GB, and its Budget stayed at 23370 MB with the card
    // at 22.9 of 24 GB. RTB_GetMemoryStatsBoth reads both at the same moment, to find out which figure is the process's.
    ComPtr<IDXGIAdapter3> g_memoryAdapter11;
    std::atomic<int> g_memGarbage{0}, g_memMeshes{0}, g_memTextures{0};

    // 2026-11-13 (without DXR there is no ray tracing, so nothing to retry):
    // why the bridge failed, for the C# side's recovery (RTB_GetFailureKind). Set where the failure is seen, from the
    // failure itself, never guessed afterwards:
    //   Unsupported - at the start, the card or system cannot do what the bridge needs: no DXR 1.1, the ray tracing feature
    //                 query itself failing, or no D3D12 device at feature level 12_0 on the game's adapter (a hard
    //                 DXGI_ERROR_UNSUPPORTED / E_NOINTERFACE, not a device removed or out of memory). Retrying cannot help.
    //   DeviceLost  - while running, the device was removed or hung (GetDeviceRemovedReason not S_OK).
    //   Running     - while running, something else failed with the device still alive (an exception, a failed resource).
    //   Init        - the start failed for any other reason, including a device removed or memory exhausted while starting:
    //                 possibly transient.
    enum FailureKind { FailNone = 0, FailDeviceLost = 1, FailUnsupported = 2, FailInit = 3, FailRunning = 4 };
    std::atomic<int> g_failureKind{FailNone};

    bool DeviceRemoved(ID3D12Device* device)
    {
        return device && device->GetDeviceRemovedReason() != S_OK;
    }
    void DlssDeviceLost(); // Upscale.h: Streamline shut down so that it lets its device go
    Camera g_camera;                    // the latest camera (RTB_SetCamera / RTB_CommitFrame)
    float g_cameraJitter[2] = {0.0f, 0.0f}; // 2026-11-13: RTB_SetCameraJitter (g_sceneMutex)
    Snapshot g_snapshots[SnapshotRing]; // committed camera frames, by frame number
    float g_shadowBrightness = 0.35f;
    float g_maxDistance = 60.0f;
    float g_normalOffset = 0.0015f;
    float g_shadowStrength = 1.0f;
    float g_contactGap = 0.0f; // shadow rays ignore occluders closer than this (m), RTB_SetContactGap
    std::atomic<bool> g_everyMeshSlot{true}; // 2026-11-14: RTB_SetEveryMeshSlot (UpdateMesh's slot condition)
    float g_aoRadius = 0.35f;  // occlusion rays look this far (m), RTB_SetAOParams
    // 0.6.6: indirect light (RTB_SetGIParams)
    bool g_giEnabled = true;
    int g_giRays = 4;
    float g_giDistance = 6.0f, g_giCharacter = 0.25f;
    float g_giEnvironment[3] = {0.35f, 0.35f, 0.38f};
    // 0.7.1: the room's realtime lights and ambient (RTB_SetRoomLights / RTB_SetRoomAmbient): a ray landing on the room
    // sees it lit by them, as Unity draws it, instead of white. 16 floats per light (see Lights in RtShaders.hlsl).
    std::vector<float> g_roomLights;
    float g_roomAmbient[3][3] = {{0.0f, 0.0f, 0.0f}, {0.0f, 0.0f, 0.0f}, {0.0f, 0.0f, 0.0f}};
    // 0.9.26: the physical sky's sun (towards it, x and z) and the CIE clear sky's scale (0: the map's colours only)
    float g_skySun[3] = {0.0f, 0.0f, 0.0f};
    float g_skySunHue[4] = {1.0f, 1.0f, 1.0f, 0.0f}; // 0.9.74
    float g_indoorCap[4] = {0.0f, 0.0f, 0.0f, 0.0f};  // 0.9.86 (g_sceneMutex)
    float g_indoorRect[4] = {0.0f, 0.0f, 0.0f, 0.0f}; // 0.9.86
    float g_fogParams[4] = {0.0f, 0.0004f, 0.003f, 0.6f}; // 0.10.13 (g_sceneMutex)
    float g_restirParams[4] = {0.0f, 8.0f, 4.0f, 12.0f};  // 0.10.15 (g_sceneMutex)
    float g_cloudParams[3][4] = {};                       // 0.10.16 (g_sceneMutex)
    float g_perfParams[4] = {1.0f, 0.0f, 0.0f, 0.0f};     // 0.10.18 (g_sceneMutex)
    float g_emitterParams[4] = {0.0f, 1.0f, 8.0f, 0.0f};  // 0.10.21 (g_sceneMutex): y on, z candidates
    float g_diParams[4] = {1.0f, 20.0f, 4.0f, 12.0f};     // 0.10.53 (g_sceneMutex): ReSTIR DI on, history cap (M), neighbours, reach
    // 2026-11-11 (M1): the reduced-size steps' size, the screen's over this (2 half size, 3 a third, 4 a quarter)
    std::atomic<int> g_rtScale{2};
    std::atomic<int> g_rtScaleApplied{2}; // what the current targets have (Unity's shaders read them with it)
    // 2026-11-17: the indirect light's spatial reuse, a neighbour's point hidden from here (GISpatialRayGen; RTB_SetGIReuseHidden):
    // 0 its light lost (to 2026-11-16), 1 the texel's own reservoir, 2 checked before the choice and left out, 3 checked, counted.
    // Sent in bits 2 - 3 of manyFilterParams[3] (bits 0 - 1: RTB_SetLightThroughSheets)
    std::atomic<int> g_freshHelp{0}; // 2026-12-16: more samples and a wider filter where the direct light has little history; bit 5
    std::atomic<int> g_steadyDirect{0}; // the glowing pieces' direct light averaged longer on still surfaces (DirectFrames); bit 11
    std::atomic<int> g_steadyReflections{0}; // the glossy reflections held steadier, by parts (ReflSteady); bits 7 - 10
    std::atomic<int> g_steadyIndirect{0}; // 2026-12-16: the indirect light's history judged against a wider spread, averaged longer; bit 6
    std::atomic<int> g_historyBetween{0}; // 2026-12-16: last frame's light read between its texels (RtShaders.hlsl FindHistory); bit 4
    std::atomic<int> g_giReuseHidden{1};
    float g_manyFilterParams[4] = {3.5f, 6.0f, 1.0f, 3.0f}; // 0.10.57 (g_sceneMutex): ManyFilterRayGen's radius, room / character;
                                                           // 2026-11-11: z the lights' size (soft shadows), 1 as they are;
                                                           // 2026-11-13: w bits (RTB_SetLightThroughSheets)
    std::atomic<void*> g_fogSrv{nullptr};
    std::atomic<int> g_fogWidth{0}, g_fogHeight{0};
    std::atomic<void*> g_manySrv{nullptr}; // 0.10.29
    std::atomic<int> g_manyWidth{0}, g_manyHeight{0};
    // stage 2 (the skin line): the light through thin skin (SkinTransmissionRayGen): x on, yzw Burley's shape distance d per
    // channel (mm); its texture for the unified shaders
    float g_skinParams[4] = {0.0f, 3.67f, 1.37f, 0.68f}; // g_sceneMutex; yzw the diffuse mean free path (mm)
    // stage 2: the slab diffusion's depths (mm): xyz z0 per channel, then (after a spare) zb per channel; Jensen 2001 skin1
    float g_skinSlab[8] = {1.30f, 0.95f, 0.67f, 0.0f, 2.81f, 2.06f, 1.46f, 0.0f}; // g_sceneMutex
    float g_skinTissues[24] = {}; // g_sceneMutex; stage 2 (2026-11-12): RTB_SetSkinTissues
    std::atomic<void*> g_skinTransSrv{nullptr};
    std::atomic<int> g_skinTransWidth{0}, g_skinTransHeight{0};
    // 2026-12-13 (the skin line): the subsurface scattering traced (SkinScatterRayGen): x on, yzw the Christensen-Burley shape
    // distance d per channel (mm, scaled as the screen-space one's); its half-size texture for the unified shaders
    float g_skinScatter[4] = {0.0f, 0.0f, 0.0f, 0.0f}; // g_sceneMutex
    std::atomic<void*> g_skinScatterSrv{nullptr};
    std::atomic<int> g_skinScatterWidth{0}, g_skinScatterHeight{0};
    bool g_roomGamma = false; // the game draws in gamma space: albedo copies (read linear) go back to gamma for the rays
    // 0.7.2: the room's average indirect light on screen (last frames), fed back as light reaching every room surface a ray
    // lands on: the bounces after the first (white walls light each other; one bounce left corners dark)
    std::atomic<float> g_bounceAverage[3] = {{0.0f}, {0.0f}, {0.0f}};
    // 2026-11-12: the characters' average indirect light on screen (the white balance's light around), smoothed like the room's
    std::atomic<float> g_charaIndirect[3] = {{0.0f}, {0.0f}, {0.0f}};
    std::atomic<bool> g_charaIndirectValid{false};
    // 2026-11-12: per probe (RTB_SetLightProbes' order) the light around on a surface there facing the camera (rgb, as drawn),
    // from the probe volume; valid where its probes answered (the realistic style's incident meter)
    std::atomic<float> g_probeAround[4][3] = {};
    std::atomic<bool> g_probeAroundValid[4] = {};
    std::atomic<float> g_placeMost{0.0f}; // the brightest of the six cards (1 + it in the fourth float)
    std::atomic<float> g_placeLight[3] = {}, g_placeReach[4] = {}; // 2026-12-15: the camera's place (ReadCounters)
    std::atomic<bool> g_placeLightValid{false}, g_placeLightFresh{false};
    std::atomic<bool> g_probeAroundHistory[4] = {}; // 2026-11-13: a smoothed value to continue from (a new scene's light in ~10 frames)
    std::atomic<bool> g_bounceValid{false};
    float g_bounceFeedback = 0.0f; // RTB_SetBounceFeedback (g_sceneMutex)
    int g_aoRays = 6;          // rays per occlusion texel

    // the game's depth copy (a Unity RFloat render texture the C# side blits _CameraDepthTexture into)
    std::mutex g_depthMutex;
    void* g_depthSource = nullptr;
    int g_depthWidth = 0, g_depthHeight = 0;
    // stage 2 (the skin line): the characters' smoothness per pixel (an RGHalf render texture the skin's pre-pass draws: R the
    // smoothness, G the distance from the camera), under g_depthMutex
    void* g_characterSmoothnessSource = nullptr;
    int g_characterSmoothnessWidth = 0, g_characterSmoothnessHeight = 0;

    struct FrameConstants
    {
        float cameraPos[4];      // xyz, w = time
        float invViewProj[16];   // row-major inverse(projection * worldToCamera), OpenGL clip space
        float lightDir[4];       // towards the light, w = mode
        float params[4];         // x preview shadow brightness, y max distance, z preview ray offset
        float badgeCenter[4];    // where the badge pyramid floats
        float invGpuViewProj[16]; // row-major inverse(GPU projection * worldToCamera)
        float shadowParams[4];   // x depth bottom-up, y normal offset per metre, z shadow strength
        float aoParams[4];       // 0.6.0: x occlusion radius (m), y rays per texel, z traced this frame, w frame number (0.6.1)
        float prevViewProj[16];  // 0.6.1: row-major GPU projection * worldToCamera of the previous traced frame
        float prevCameraPos[4];  // 0.6.1: xyz its camera, w 1 when there is one (the occlusion history is usable)
        float giParams[4];       // 0.6.6: x traced this frame, y rays per texel, z ray length (m), w what a character returns
        float giEnvironment[4];  // 0.6.6: rgb what a ray that leaves (beyond the length) returns
        float roomParams[4];     // 0.7.1: x room lights, y 1 = gamma space (albedo to gamma)
        float roomAmbient[3][4]; // 0.7.1: Unity's ambient above, at the horizon, below (rgb)
        float lights[MaxRoomLights][16]; // 0.7.1: the room's lights, 4 float4 each (Lights in RtShaders.hlsl)
        float bounce[4];         // 0.7.2: rgb the room's average indirect light (0: not measured yet), w how much of it feeds back
        float unified[4];        // 0.8.0: x unified lighting, y the one reflectance, z the brightest a ray may bring back
        float material[4];       // 0.8.5: x 1 = the room's own colours for the bounces, y their scale; 0.8.7: z the key light's
                                 // shadow-mask blockers (0: characters only), w probes
        float probes[4][4];      // 0.8.7: points on the characters (xyz) from which each light's reach is traced
        float emission[4];       // 0.8.8: x how strongly glowing surfaces light their surroundings
        float reflection[4];     // 0.9.1: x on, y the least smoothness traced, z the sky seen in reflections, w most frames averaged
        float probeVolume[4];    // 0.9.2: xyz the volume's first cell, w the spacing
        float probeParams[4];    // 0.9.2: x on, y hysteresis
        float probeRotation[3][4]; // 0.9.2: this frame's random rotation of the probes' rays (rows)
        float waterRects[4][4];  // 0.9.4: water surfaces: min x, min z, max x, max z
        float waterHeights[4];   // 0.9.4: their heights
        float waterParams[4];    // 0.9.4: x how many, y their smoothness
        float skySunHue[4];      // 0.9.74: rgb the sun's hue (luma 1) for the sky round it, w 1 when set
        float indoorCap[4];      // 0.9.86: x the roof's height, y the floor's, z 1 when on (an indoor map)
        float indoorRect[4];     // 0.9.86: the building's footprint: min x, min z, max x, max z
        float fogParams[4];      // 0.10.13: x on, y the open air's scattering (1/m), z indoors (dust), w the phase's anisotropy g
        float restirParams[4];   // 0.10.15: x 0 off / 1 on, no history yet / 2 on; y the history's cap (frames), z neighbours, w their reach (texels)
        float cloudParams[3][4]; // 0.10.16: the cloud layer: (coverage, height, drift x, drift z), (size, depth (m), shadows, on), (sun light rgb, set)
        float perfParams[4];     // 0.10.18: x 1 = see-through surfaces let light through
        float emitterParams[4];  // 0.10.21: x the glowing ranges listed, y on, z candidates per texel
        float skinParams[4];     // stage 2 (the skin line): x the light through thin skin on, yzw the diffuse mean free path (mm)
        float skinSlab[8];       // stage 2: xyz z0 per channel (mm), then xyz zb per channel (mm): the slab diffusion's depths
        float diParams[4];       // 0.10.53: ReSTIR DI: x 0 off / 1 on, no history yet / 2 on; y the history's cap (M), z neighbours, w reach
        float manyFilterParams[4]; // 0.10.57: ManyFilterRayGen's radius (half-size texels): x room, y character
        float rtScale[4];          // 2026-11-11: x the reduced-size steps' scale (2 half size, 3, 4)
        float skinTissues[6][4];   // stage 2 (2026-11-12): the lips' then the mucosa's slab optics: mfp, z0, zb (mm), w 1 measured
        float waterWave[4];        // 2026-12-13: the water's waves: x time (s, Unity's level time), yz the wind's direction (xz), w 1 the reference (no waves, rays by all the slopes)
        float skinScatter[4];      // 2026-12-13 (the skin line): x the traced subsurface scattering on, yzw Burley's d per channel (mm)
    };
    static_assert(sizeof(FrameConstants) <= ConstantsSize, "constants must fit their block");

    // ---- everything on the GPU side; created and used on Unity's render thread only

    // 0.9.55 / 0.10.71: the seam groups and the smooth normals, and their workers (MeshNormals.h)
    using meshnormals::PositionsAndNormals;
    using meshnormals::SeamGroups;

    // Per mesh: vertices go through one upload buffer per frame slot (the CPU rewrites a slot's buffer only after the
    // slot's fence, so never one a build in flight still reads; the BLAS keeps its own copy of the geometry). The BLAS
    // and its scratch are rebuilt in place: frames run one after another on the one queue, so last frame's trace is done
    // with it before this frame's build starts; they are only replaced when they must grow.
    struct GpuMesh
    {
        SeamGroups seams; // 0.9.55: for PositionsAndNormals
        ComPtr<ID3D12Resource> vertexUpload[FrameSlots];
        UINT vertexCapacity[FrameSlots] = {};
        ComPtr<ID3D12Resource> indexUpload;
        UINT indexCount = 0;
        uint64_t indexVersion = 0;
        ComPtr<ID3D12Resource> blas;
        ComPtr<ID3D12Resource> scratch;
        UINT64 blasCapacity = 0;
        UINT64 scratchCapacity = 0;
        UINT blasMadeFrame = 0, blasBuiltFrame = 0; // 2026-12-12: for the device-loss log (g_tlasFrames)
        uint64_t builtVertexVersion = 0;
        uint64_t builtIndexVersion = 0;
        bool built = false;
        uint64_t builtOmmKey = 0; // 0.9.78: the micromaps its bottom level was built with (0: none)
        int skinWaitFrames = 0;   // 2026-11-11: frames its GPU skin has waited for its normals or the budget
        // 2026-11-11 (the foliage LOD): its vertices' bounding sphere in its own space (centre, radius), with the vertices it was
        // taken from
        float boundsCentre[3] = {}, boundsRadius = 0.0f;
        uint64_t boundsVertexVersion = ~0ull;
        // 0.3.3: uv0 (for the any-hit shader), the descriptor slot of the index / UV views, the geometry layout the
        // bottom level was built with (ranges and which of them are opaque)
        ComPtr<ID3D12Resource> uvUpload;
        uint64_t uvVersion = 0;
        UINT descriptorSlot = NoSlot;
        uint64_t slotIndexVersion = 0, slotUvVersion = 0;
        // 0.6.6: uv1 (lightmap coordinates) for the room's meshes
        ComPtr<ID3D12Resource> uv1Upload;
        uint64_t uv1Version = 0, slotUv1Version = 0;
        // 0.7.1: the room meshes' positions, kept for the hit shader (the hit's normal); the vertex uploads change per slot
        ComPtr<ID3D12Resource> positionUpload;
        uint64_t positionVersion = 0, slotPositionVersion = 0;
        // 0.9.52: the buffer holds the smooth normals too (made from the indices as well); each upload counted for the slot
        uint64_t positionIndexVersion = 0, positionUploads = 0;
        size_t positionBytes = 0;
        bool hasPositions = false;
        std::vector<uint64_t> builtLayout;
        // 0.9.0: GPU skinning: the rest positions and the skin on the GPU, the posed positions the skinning writes (the
        // bottom level's vertices then), which skin and pose they hold
        ComPtr<ID3D12Resource> skinRest, skinInfluences, skinSlots, skinOut;
        uint64_t skinDataVersion = 0, skinVertexVersion = 0, skinnedPose = 0;
        uint64_t skinRestIndexVersion = 0; // 2026-11-13: the triangles skinRest's normals were made from (it is kept over a new skin)
        int skinnedPalette = 0;
        // 2026-11-11: blend shapes on the GPU: the per-vertex ranges and entries, which morphs and weights the pose holds
        ComPtr<ID3D12Resource> morphOffsets, morphEntries;
        uint64_t morphDataVersion = 0, skinnedMorphWeights = 0;
        uint32_t morphShapes = 0;
        bool skinOutReadable = false; // NON_PIXEL_SHADER_RESOURCE (the builds read it), else UNORDERED_ACCESS
        bool skinnedThisFrame = false;
        bool skinReady = false;
        // 0.9.52: the posed buffer holds the posed normals after the positions; counted each time it is made (its SRV)
        bool skinHasNormals = false;
        uint64_t skinOutGeneration = 0;
        // 0.9.0: refits: the characters' bottom levels are built to allow updates and refitted from new positions
        UINT builtVertexCount = 0;
        bool builtAllowUpdate = false, builtSkinned = false;
        int refits = 0;
        int fullBuilds = 0; // 2026-11-11: full builds since the mesh came (the first few come sooner, below)
        // 0.10.42: where its vertices were last frame (the motion; MeshPrevPositions): a skinned mesh's last pose (skinOut
        // copied here before each frame's skinning), a CPU mesh's last position buffer (kept when a new one replaces it,
        // the current one again once it stays); and its transform last frame
        ComPtr<ID3D12Resource> skinPrev;
        bool skinPrevValid = false;
        ComPtr<ID3D12Resource> prevPositionUpload;
        size_t prevPositionBytes = 0;
        uint64_t prevPositionChanges = 0, slotPrevVersion = 0;
        float lastTransform[12] = {};
        bool hasLastTransform = false;
        // 0.10.71: the first normals (or after new triangles) asked of the workers: for which vertices and indices
        bool normalsAsked = false;
        uint64_t normalsAskedVertex = 0, normalsAskedIndex = 0;
    };

    // a material's texture alpha, copied once into an R8 texture both devices share
    struct AlphaTexture
    {
        ComPtr<ID3D11Texture2D> texture11;
        ComPtr<ID3D12Resource> texture12;
        UINT slot = NoSlot;
        UINT64 lastUsed = 0;
        bool failed = false; // the source could not be read: such materials stay opaque
        // 0.9.78: read back once to the CPU when a cut-out surface's micromaps are to be baked from it
        bool wantCpu = false;
        std::shared_ptr<const omm::RawAlpha> cpu;
        ComPtr<ID3D12Resource> readback;
        UINT64 readbackFence = 0;
        D3D12_PLACED_SUBRESOURCE_FOOTPRINT readbackFootprint = {};
    };

    // 0.9.78: a mesh's opacity micromaps: the array (built from the worker's bake), the per-triangle index buffer, which
    // submeshes link to them, the bake they hold and the one asked for
    struct GpuOmm
    {
        uint64_t key = 0, pendingKey = 0;
        ComPtr<ID3D12Resource> array, scratch, input, descs, indices;
        std::vector<uint8_t> surfaceUsed;
    };

    struct Bridge
    {
        ComPtr<ID3D11Device5> dev11;
        ComPtr<ID3D11DeviceContext4> ctx11;
        ComPtr<ID3D12Device5> dev12;
        ComPtr<ID3D12CommandQueue> queue;
        ComPtr<ID3D12CommandAllocator> allocators[FrameSlots];
        ComPtr<ID3D12GraphicsCommandList4> list;

        // one shared fence: D3D11 signals "Unity's work so far is queued", D3D12 signals "the trace is done"
        ComPtr<ID3D12Fence> fence12;
        ComPtr<ID3D11Fence> fence11;
        HANDLE fenceEvent = nullptr;
        UINT64 fenceValue = 0;
        UINT64 slotFence[FrameSlots] = {};
        UINT frameIndex = 0;

        // preview and badge (shared with D3D11, drawn by Unity's GUI)
        ComPtr<ID3D12Resource> output12, badge12;
        ComPtr<ID3D11Texture2D> output11, badge11;
        ComPtr<ID3D11ShaderResourceView> outputSrv, badgeSrv;
        UINT width = 0, height = 0;

        // milestone 3: the depth copy and the ray-traced shadow mask (shared), sized like the game's depth texture
        ComPtr<ID3D12Resource> depth12, mask12;
        ComPtr<ID3D11Texture2D> depth11, mask11;
        ComPtr<ID3D11ShaderResourceView> maskSrv;
        // 0.8.0: the main lights' visibility (rgba = light 0 - 3), the depth's size
        ComPtr<ID3D12Resource> lightMask12;
        ComPtr<ID3D12Resource> lightRaw12, lightHistory12[2]; // 0.9.67: the lights' visibility before its history, the history
        ComPtr<ID3D11Texture2D> lightMask11;
        ComPtr<ID3D11ShaderResourceView> lightMaskSrv;
        std::vector<ComPtr<ID3D11ShaderResourceView>> retiredLightMaskViews;
        // 0.6.0: ambient occlusion at half the depth's size: the rays' result (D3D12 only), and after the depth-aware blur
        // (shared, read by the unified shaders as _KKSU_RTAO). Views Unity was given stay alive until shutdown.
        ComPtr<ID3D12Resource> aoRaw12, ao12;
        // 0.6.1: occlusion history (x occlusion, y view distance, z frames averaged), two textures read / written in turn;
        // the previous frame's camera to find where a texel was then
        ComPtr<ID3D12Resource> aoHistory12[2];
        // 0.6.3: the occlusion of the room's pixels only (1 on characters and where nothing is), for the room composite
        ComPtr<ID3D12Resource> roomAo12;
        // 0.6.6: indirect light, as the occlusion: the rays' result, its history (rgb, frames), after the blur (shared)
        ComPtr<ID3D12Resource> giRaw12, giHistory12[2], gi12;
        ComPtr<ID3D11Texture2D> gi11;
        // 0.9.1: reflections: the rays' result, its history, after the filter (shared with Unity)
        ComPtr<ID3D12Resource> reflRaw12, reflHistory12[2], refl12;
        // 0.9.2: the probe volume: rays, irradiance tiles, distance tiles, state
        ComPtr<ID3D12Resource> probeRays12, probeIrradiance12, probeDistance12, probeState12;
        ComPtr<ID3D12Resource> probeIrradianceCopy12, probeDistanceCopy12; // 0.10.18: read through the sampler
        ComPtr<ID3D11Texture2D> refl11;
        ComPtr<ID3D11ShaderResourceView> reflSrv;
        // 0.10.13: the air's light (sunlight scattered by the haze and dust along the view rays): history x2, the result
        // (shared with Unity: rgb what the air sends towards the camera, a how much of what lies behind gets through)
        ComPtr<ID3D12Resource> fogHistory12[2], fog12;
        ComPtr<ID3D11Texture2D> fog11;
        ComPtr<ID3D11ShaderResourceView> fogSrv;
        ComPtr<ID3D12Resource> manyHistory12[2], many12; // 0.10.29: lights 4 - 15 direct (twice as wide)
        ComPtr<ID3D12Resource> motion12; // 0.10.42: per half-size texel where its surface was last frame (xyz: that minus now)
        ComPtr<ID3D12Resource> surfaceNormals12; // 0.10.43: per half-size texel a character's smooth normal (packed), 0 elsewhere
        ComPtr<ID3D11Texture2D> many11;
        ComPtr<ID3D11ShaderResourceView> manySrv;
        D3D12_GPU_VIRTUAL_ADDRESS fogRayGenRecord = 0, fogFilterRayGenRecord = 0; // 0.10.26: + its filter
        D3D12_GPU_VIRTUAL_ADDRESS referenceRayGenRecord = 0; // 0.10.28: the reference path tracer
        D3D12_GPU_VIRTUAL_ADDRESS manyLightRayGenRecord = 0, manyFilterRayGenRecord = 0; // 0.10.29: lights 4 - 15 direct, its filter
        D3D12_GPU_VIRTUAL_ADDRESS skinTransRayGenRecord = 0; // stage 2 (the skin line): the light through thin skin
        ComPtr<ID3D12Resource> skinTrans12;                   // stage 2: its half-size texture (shared with Direct3D 11)
        ComPtr<ID3D11Texture2D> skinTrans11;
        ComPtr<ID3D11ShaderResourceView> skinTransSrv;
        // 2026-12-13 (the skin line): the traced subsurface scattering: the result (shared with Unity) and its history x2
        D3D12_GPU_VIRTUAL_ADDRESS skinScatterRayGenRecord = 0;
        ComPtr<ID3D12Resource> skinScatter12, skinScatterHistory12[2];
        ComPtr<ID3D11Texture2D> skinScatter11, skinScatterHistory11[2];
        ComPtr<ID3D11ShaderResourceView> skinScatterSrv;
        UINT64 referenceFrames = 0;                          // 0.10.28: frames averaged while the camera stays
        float referenceCamera[20] = {};                     // 0.10.31: and the bounces kept (a change starts again)
        // 0.10.15: ReSTIR GI: each half-size texel's reservoir (the indirect light's chosen sample, its weight, how many it
        // stands for), this frame's and last frame's (root UAVs u28 / u29), and the spatial reuse's ray generation shader
        ComPtr<ID3D12Resource> giReservoirs12[2];
        UINT64 giReservoirFrames = 0;
        ComPtr<ID3D12Resource> diReservoirs12[2]; // 0.10.53: ReSTIR DI's reservoirs (lights 4 - 15, the glowing pieces)
        UINT64 diReservoirFrames = 0;
        D3D12_GPU_VIRTUAL_ADDRESS manySpatialRayGenRecord = 0; // 0.10.53
        D3D12_GPU_VIRTUAL_ADDRESS screenMotionRayGenRecord = 0; // 2026-11-11: super resolution's motion vectors
        ID3D12Resource* screenMotionBound = nullptr; // the texture HeapScreenMotion views (the upscaler's)
        D3D12_GPU_VIRTUAL_ADDRESS giSpatialRayGenRecord = 0;
        // 0.10.18: the clouds' sky map (512 x 256) and shadow map (256 x 256), float4 each, built once a frame
        ComPtr<ID3D12Resource> cloudMaps12;
        // 0.10.21: the glowing ranges listed as lights (per frame slot, upload) and their power / running sum (UAV)
        ComPtr<ID3D12Resource> emitters[FrameSlots];
        EmitterRangeCpu* emitterData[FrameSlots] = {};
        ComPtr<ID3D12Resource> emitterPower12;
        D3D12_GPU_VIRTUAL_ADDRESS emitterPowerRayGenRecord = 0, emitterCdfRayGenRecord = 0;
        D3D12_GPU_VIRTUAL_ADDRESS cloudMapRayGenRecord = 0;
        std::vector<ComPtr<ID3D11ShaderResourceView>> retiredReflViews;
        ComPtr<ID3D11ShaderResourceView> giSrv;
        std::vector<ComPtr<ID3D11ShaderResourceView>> retiredGiViews;
        ComPtr<ID3D11Texture2D> roomAo11;
        ComPtr<ID3D11ShaderResourceView> roomAoSrv;
        float prevViewProj[16] = {};
        float prevCameraPos[3] = {};
        float prevJitter[2] = {}; // 2026-11-13: the jitter in prevViewProj (Camera::jitter)
        bool prevValid = false;
        int prevOrientation = -1; // the depth row order the history was traced with: a change makes it useless
        UINT aoFrame = 0;
        ComPtr<ID3D11Texture2D> ao11;
        ComPtr<ID3D11ShaderResourceView> aoSrv;
        std::vector<ComPtr<ID3D11ShaderResourceView>> retiredAoViews;
        UINT aoWidth = 0, aoHeight = 0;
        UINT rtScale = 2; // 2026-11-11: what the reduced-size targets were made for (g_rtScale)
        // Unity's RFloat depth copy: our own reference keeps the D3D11 texture alive should Unity release it first
        ComPtr<ID3D11Texture2D> depthSourceTexture;
        void* depthSource = nullptr;
        UINT depthWidth = 0, depthHeight = 0;
        // stage 2 (the skin line): the characters' smoothness per pixel: Unity's texture (kept alive), its copy shared with D3D12
        ComPtr<ID3D11Texture2D> characterSmoothnessSourceTexture, characterSmoothness11;
        ComPtr<ID3D12Resource> characterSmoothness12;
        void* characterSmoothnessSource = nullptr;

        // composite: D3D11 objects, used inside a swapped-in device context state so Unity's own state is untouched
        ComPtr<ID3D11DeviceContext1> ctx11v1;
        ComPtr<ID3DDeviceContextState> compositeState;
        ComPtr<ID3D11VertexShader> compositeVs;
        ComPtr<ID3D11PixelShader> compositePs;
        ComPtr<ID3D11BlendState> blendMin, blendReplace, blendMultiply;
        ComPtr<ID3D11PixelShader> roomAoPs;
        ComPtr<ID3D11RasterizerState> raster;
        ComPtr<ID3D11DepthStencilState> noDepth;
        ComPtr<ID3D11Buffer> compositeConstants;
        // 0.3.3: the texture alpha copies (keyed by SceneMaterial::textureKey) and how they are drawn
        ComPtr<ID3D11PixelShader> alphaPs;
        ComPtr<ID3D11SamplerState> linearSampler;
        ComPtr<ID3D11Buffer> alphaConstants; // AlphaParams in Alpha.hlsl (32 bytes)
        std::unordered_map<uint64_t, AlphaTexture> alphaTextures;
        // 0.6.6: colour copies (by texture key) and lightmap copies (by lightmap key), in the same texture slots
        std::unordered_map<uint64_t, AlphaTexture> colorTextures, lightmapTextures;
        ComPtr<ID3D11PixelShader> copyPs;
        ComPtr<ID3D11Buffer> copyConstants; // 0.8.6: CopyParams in Copy.hlsl (112 bytes)
        // descriptor slots: free ones, and ones given up this frame / waiting for the GPU (the heap entry may still be
        // read by a frame in flight until its fence value is reached)
        std::vector<UINT> freeTextureSlots, freeMeshSlots;
        std::vector<std::pair<bool, UINT>> pendingSlots; // (texture slot?, slot), tagged with the fence on submit
        std::deque<std::pair<UINT64, std::pair<bool, UINT>>> slotGarbage;
        // per frame slot: the geometry records (root SRV t2)
        ComPtr<ID3D12Resource> records[FrameSlots];
        GeometryRecord* recordData[FrameSlots] = {};
        UINT recordCapacity[FrameSlots] = {};

        ComPtr<ID3D12DescriptorHeap> heap;
        UINT descriptorSize = 0;
        ComPtr<ID3D12RootSignature> rootSignature;
        ComPtr<ID3D12StateObject> pipeline;
        // 0.9.0: GPU skinning: its root signature and pipeline, the palettes of each frame slot
        ComPtr<ID3D12RootSignature> skinRootSignature;
        ComPtr<ID3D12PipelineState> skinPipeline;
        ComPtr<ID3D12Resource> paletteUpload[FrameSlots];
        UINT64 paletteCapacity[FrameSlots] = {};
        ComPtr<ID3D12Resource> shaderTable;
        D3D12_GPU_VIRTUAL_ADDRESS aoFilter2RayGenRecord = 0, aoFilter4RayGenRecord = 0; // 0.8.2
        D3D12_GPU_VIRTUAL_ADDRESS giRayGenRecord = 0;                                   // 0.8.4
        D3D12_GPU_VIRTUAL_ADDRESS reflRayGenRecord = 0, reflTemporalRayGenRecord = 0, reflFilterRayGenRecord = 0; // 0.9.1
        D3D12_GPU_VIRTUAL_ADDRESS probeRayGenRecord = 0, probeStateRayGenRecord = 0, probeIrradianceRayGenRecord = 0,
                                  probeDistanceRayGenRecord = 0; // 0.9.2
        D3D12_GPU_VIRTUAL_ADDRESS lightTemporalRayGenRecord = 0; // 0.9.67
        D3D12_GPU_VIRTUAL_ADDRESS rayGenRecord = 0, badgeRayGenRecord = 0, shadowRayGenRecord = 0, aoRayGenRecord = 0, aoBlurRayGenRecord = 0,
                                  aoTemporalRayGenRecord = 0;
        D3D12_GPU_VIRTUAL_ADDRESS missTable = 0, hitTable = 0;

        // milestone 1 test triangle, the badge pyramid
        ComPtr<ID3D12Resource> testVertices, testBlas, testBlasScratch;
        ComPtr<ID3D12Resource> pyramidVertices, pyramidIndices, pyramidBlas, pyramidBlasScratch;

        // the characters
        std::unordered_map<int, GpuMesh> meshes;
        // 0.9.78: opacity micromaps: DXR 1.2 on this device, per mesh, the worker, the alpha copies read back this frame
        bool ommSupported = false;
        std::unordered_map<int, GpuOmm> omms;
        std::unique_ptr<omm::Baker> baker;
        std::vector<uint64_t> ommReadbacks;
        // 0.10.71: the first normals of new meshes made on worker threads, the finished ones not yet uploaded; meshes Unity
        // keeps only on the GPU, being read
        std::unique_ptr<meshnormals::Worker> normals;
        std::unordered_map<int, meshnormals::Result> readyNormals;
        std::vector<GpuReadInFlight> readsInFlight;

        // per frame slot: constants, instance descriptions, counter readback
        ComPtr<ID3D12Resource> constants[FrameSlots];
        unsigned char* constantsData[FrameSlots] = {};
        ComPtr<ID3D12Resource> instances[FrameSlots];
        D3D12_RAYTRACING_INSTANCE_DESC* instanceData[FrameSlots] = {};
        UINT instanceCapacity[FrameSlots] = {};
        bool slotHasCounters[FrameSlots] = {};
        unsigned slotCounterGeneration[FrameSlots] = {};

        ComPtr<ID3D12Resource> tlas, tlasScratch;
        UINT64 tlasCapacity = 0, tlasScratchCapacity = 0;

        // orientation check counters: a UAV the shadow pass adds to, zeroed from an upload buffer, read back per slot
        ComPtr<ID3D12Resource> counters, countersZero, countersReadback;
        const uint32_t* countersData = nullptr;

        ComPtr<ID3D12QueryHeap> timestamps;
        ComPtr<ID3D12Resource> timestampReadback;
        const UINT64* timestampData = nullptr;
        UINT64 timestampFrequency = 0;
        bool slotHasTiming[FrameSlots] = {};

        // resources replaced or dropped this frame (tagged with this frame's fence on submit), and older ones waiting
        // for the GPU to pass their fence value
        std::vector<ComPtr<ID3D12Resource>> pendingGarbage;
        std::deque<std::pair<UINT64, ComPtr<ID3D12Resource>>> garbage;

        ~Bridge()
        {
            if (fenceEvent)
                CloseHandle(fenceEvent);
        }
    };

    std::unique_ptr<Bridge> g_bridge;

    bool CreateBuffer(ID3D12Device* device, UINT64 size, D3D12_HEAP_TYPE heapType, D3D12_RESOURCE_FLAGS flags,
                      D3D12_RESOURCE_STATES state, ComPtr<ID3D12Resource>& result)
    {
        D3D12_HEAP_PROPERTIES heap = {};
        heap.Type = heapType;
        D3D12_RESOURCE_DESC desc = {};
        desc.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
        desc.Width = size;
        desc.Height = 1;
        desc.DepthOrArraySize = 1;
        desc.MipLevels = 1;
        desc.Format = DXGI_FORMAT_UNKNOWN;
        desc.SampleDesc.Count = 1;
        desc.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
        desc.Flags = flags;
        CHECK(device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, state, nullptr, IID_PPV_ARGS(&result)));
        return true;
    }

    bool CreateUploadBuffer(ID3D12Device* device, UINT64 size, ComPtr<ID3D12Resource>& result)
    {
        return CreateBuffer(device, size, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ, result);
    }

    bool CreateUavBuffer(ID3D12Device* device, UINT64 size, D3D12_RESOURCE_STATES state, ComPtr<ID3D12Resource>& result)
    {
        return CreateBuffer(device, size, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, state, result);
    }

    bool WriteUpload(ID3D12Resource* buffer, const void* data, size_t size)
    {
        void* mapped = nullptr;
        D3D12_RANGE noRead = {0, 0};
        CHECK(buffer->Map(0, &noRead, &mapped));
        memcpy(mapped, data, size);
        buffer->Unmap(0, nullptr);
        return true;
    }

    D3D12_RESOURCE_BARRIER Transition(ID3D12Resource* resource, D3D12_RESOURCE_STATES before, D3D12_RESOURCE_STATES after)
    {
        D3D12_RESOURCE_BARRIER barrier = {};
        barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
        barrier.Transition.pResource = resource;
        barrier.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
        barrier.Transition.StateBefore = before;
        barrier.Transition.StateAfter = after;
        return barrier;
    }

    // a UAV barrier on every resource (null): all acceleration structure builds above finish before what follows
    D3D12_RESOURCE_BARRIER GlobalUavBarrier()
    {
        D3D12_RESOURCE_BARRIER barrier = {};
        barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV;
        barrier.UAV.pResource = nullptr;
        return barrier;
    }

#include "HangProbe.h" // 2026-12-12: the last frames' notes, for a hang's dump

    // 2026-11-13 (the live test: five device hangs, every one of them on a DispatchRays): a DRED breadcrumb gives an opcode
    // index, so "it stopped on DISPATCH_RAYS number ten" is all the post-mortem could say, and naming that pass took a hand
    // count through the recording code. Each dispatch's pass is recorded here as the list is built, in order, and the
    // post-mortem turns the index into a name. The order is the LAST FRAME RECORDED, not the one that hung: with three frame
    // slots the CPU is usually one or two frames ahead of the GPU when the hang is seen. The name is right when that frame
    // enabled the same passes as the hung one (same count of dispatches, which the log checks and prints), and only then.
    std::vector<const char*> g_passOrder;
    // 2026-11-13 (the keep-across-maps repro: 46 hangs, every name "past the end"): the frame recorded after a hang often
    // has no dispatches at all (the bridge stops tracing once it sees trouble), so the last frame alone named nothing. The
    // last few frames that had dispatches are kept too, newest first, and the post-mortem takes the newest whose count
    // matches the list that hung
    constexpr int PassOrderHistory = 4;
    std::vector<const char*> g_passOrderHistory[PassOrderHistory];
    int g_passOrderNewest = -1;

    void KeepPassOrder()
    {
        if (g_passOrder.empty())
            return;
        g_passOrderNewest = (g_passOrderNewest + 1) % PassOrderHistory;
        g_passOrderHistory[g_passOrderNewest].swap(g_passOrder);
        g_passOrder.clear();
    }

    // the frame whose order names the hung list: the current one or a kept one, newest first, the first with the same
    // count of dispatches; failing that the newest with any (a guess). age: 0 for the current frame, n for the n-th kept
    const std::vector<const char*>* PassOrderFor(size_t total, int& age, bool& sameCount)
    {
        const std::vector<const char*>* fallback = nullptr;
        int fallbackAge = -1;
        for (int k = 0; k <= PassOrderHistory; k++)
        {
            const std::vector<const char*>* order = nullptr;
            if (k == 0)
                order = &g_passOrder;
            else if (g_passOrderNewest >= 0)
                order = &g_passOrderHistory[(g_passOrderNewest - (k - 1) + PassOrderHistory) % PassOrderHistory];
            if (!order || order->empty())
                continue;
            if (order->size() == total)
            {
                age = k;
                sameCount = true;
                return order;
            }
            if (!fallback)
            {
                fallback = order;
                fallbackAge = k;
            }
        }
        age = fallbackAge;
        sameCount = false;
        return fallback;
    }

    const char* PassName(const Bridge& b, D3D12_GPU_VIRTUAL_ADDRESS a)
    {
        if (a == b.cloudMapRayGenRecord) return "cloud maps";
        if (a == b.emitterPowerRayGenRecord) return "emitter power";
        if (a == b.emitterCdfRayGenRecord) return "emitter cdf";
        if (a == b.shadowRayGenRecord) return "shadows";
        if (a == b.lightTemporalRayGenRecord) return "light history";
        if (a == b.aoRayGenRecord) return "occlusion";
        if (a == b.screenMotionRayGenRecord) return "screen motion";
        if (a == b.probeRayGenRecord) return "probes";
        if (a == b.probeStateRayGenRecord) return "probe state";
        if (a == b.probeIrradianceRayGenRecord) return "probe irradiance";
        if (a == b.probeDistanceRayGenRecord) return "probe distance";
        if (a == b.giRayGenRecord) return "indirect light";
        if (a == b.giSpatialRayGenRecord) return "indirect light spatial";
        if (a == b.reflRayGenRecord) return "reflections";
        if (a == b.reflTemporalRayGenRecord) return "reflection history";
        if (a == b.reflFilterRayGenRecord) return "reflection filter";
        if (a == b.referenceRayGenRecord) return "reference path tracing";
        if (a == b.fogRayGenRecord) return "light in the air";
        if (a == b.fogFilterRayGenRecord) return "light in the air filter";
        if (a == b.manyLightRayGenRecord) return "many lights";
        if (a == b.manySpatialRayGenRecord) return "many lights spatial";
        if (a == b.manyFilterRayGenRecord) return "many lights filter";
        if (a == b.skinTransRayGenRecord) return "light through skin";
        if (a == b.skinScatterRayGenRecord) return "light scattered under skin";
        if (a == b.aoTemporalRayGenRecord) return "occlusion history";
        if (a == b.aoBlurRayGenRecord) return "occlusion blur";
        if (a == b.aoFilter2RayGenRecord) return "occlusion filter 2";
        if (a == b.aoFilter4RayGenRecord) return "occlusion filter 4";
        if (a == b.rayGenRecord) return "preview";
        if (a == b.badgeRayGenRecord) return "badge";
        return "unnamed";
    }

    void MarkTrace(Bridge& b, const char* what) // 2026-12-12: a mark in the trace list, kept in its frame's order
    {
        g_traceMarks.push_back(what);
        MarkList(b.list.Get(), b.frameIndex, what);
    }

    void DispatchNamed(Bridge& b, const D3D12_DISPATCH_RAYS_DESC& dispatch)
    {
        const char* name = PassName(b, dispatch.RayGenerationShaderRecord.StartAddress);
        g_passOrder.push_back(name);
        if (FrameNote* note = CurrentFrameNote())
            note->passes.push_back(name);
        MarkTrace(b, name); // 2026-12-12: read back by name after a hang
        b.list->DispatchRays(&dispatch);
    }

    void Discard(Bridge& b, ComPtr<ID3D12Resource>& resource)
    {
        if (resource)
            b.pendingGarbage.push_back(std::move(resource));
        resource.Reset();
    }

    void CollectGarbage(Bridge& b)
    {
        const UINT64 completed = b.fence12->GetCompletedValue();
        // 2026-11-14 (the route: 218 - 278 ms in one render event as a map's resources went at once): at most 4 ms of releasing a
        // frame, the rest the next frames (they are done with already: only the time to let them go is spread)
        const double started = NowMs();
        int released = 0;
        while (!b.garbage.empty() && b.garbage.front().first <= completed)
        {
            b.garbage.pop_front();
            if ((++released & 15) == 0 && NowMs() - started > 4.0)
                break;
        }
        g_memGarbage = static_cast<int>(b.garbage.size() + b.pendingGarbage.size());
        g_memMeshes = static_cast<int>(b.meshes.size());
        g_memTextures = static_cast<int>(b.alphaTextures.size() + b.colorTextures.size() + b.lightmapTextures.size());
        while (!b.slotGarbage.empty() && b.slotGarbage.front().first <= completed)
        {
            const std::pair<bool, UINT> slot = b.slotGarbage.front().second;
            (slot.first ? b.freeTextureSlots : b.freeMeshSlots).push_back(slot.second);
            b.slotGarbage.pop_front();
        }
    }

    // ---- 0.10.67: the memory ledger (the performance probe)

    // the bytes a D3D12 resource takes (as the device places it), and whether they are system memory (upload / readback)
    UINT64 LedgerBytes(ID3D12Device* device, ID3D12Resource* r, bool& system)
    {
        system = false;
        if (!device || !r)
            return 0;
        D3D12_RESOURCE_DESC desc = r->GetDesc();
        D3D12_HEAP_PROPERTIES heap = {};
        D3D12_HEAP_FLAGS flags = D3D12_HEAP_FLAG_NONE;
        if (SUCCEEDED(r->GetHeapProperties(&heap, &flags)))
            system = heap.Type == D3D12_HEAP_TYPE_UPLOAD || heap.Type == D3D12_HEAP_TYPE_READBACK ||
                     (heap.Type == D3D12_HEAP_TYPE_CUSTOM && heap.MemoryPoolPreference == D3D12_MEMORY_POOL_L0);
        const D3D12_RESOURCE_ALLOCATION_INFO info = device->GetResourceAllocationInfo(0, 1, &desc);
        return info.SizeInBytes == UINT64_MAX ? desc.Width : info.SizeInBytes;
    }

    // bytes per texel of the formats the bridge's D3D11 textures use (the views kept after a resize)
    UINT LedgerTexelBytes(DXGI_FORMAT format)
    {
        switch (format)
        {
        case DXGI_FORMAT_R8_UNORM: case DXGI_FORMAT_R8_TYPELESS:
            return 1;
        case DXGI_FORMAT_R8G8_UNORM: case DXGI_FORMAT_R8G8_TYPELESS: case DXGI_FORMAT_R16_FLOAT:
            return 2;
        case DXGI_FORMAT_R16G16B16A16_FLOAT: case DXGI_FORMAT_R16G16B16A16_TYPELESS: case DXGI_FORMAT_R32G32_FLOAT:
            return 8;
        case DXGI_FORMAT_R32G32B32A32_FLOAT: case DXGI_FORMAT_R32G32B32A32_UINT:
            return 16;
        default:
            return 4; // R8G8B8A8, R32_FLOAT, R16G16_FLOAT, R11G11B10, R32_UINT
        }
    }

    UINT64 LedgerViewBytes(ID3D11ShaderResourceView* view)
    {
        if (!view)
            return 0;
        ComPtr<ID3D11Resource> resource;
        view->GetResource(&resource);
        ComPtr<ID3D11Texture2D> texture;
        if (!resource || FAILED(resource.As(&texture)))
            return 0;
        D3D11_TEXTURE2D_DESC desc = {};
        texture->GetDesc(&desc);
        return static_cast<UINT64>(desc.Width) * desc.Height * LedgerTexelBytes(desc.Format) * std::max<UINT>(desc.ArraySize, 1u);
    }

    // counts what the bridge's resources take, by module, at most every two seconds (render thread: it owns the bridge)
    void UpdateLedger(Bridge& b)
    {
        const ULONGLONG now = GetTickCount64();
        {
            std::lock_guard<std::mutex> lock(g_ledgerMutex);
            if (g_ledgerAt != 0 && now - g_ledgerAt < 2000)
                return;
        }
        ID3D12Device* device = b.dev12.Get();
        double bytes[LedgerCount] = {};
        auto add = [&](int category, ID3D12Resource* r) {
            bool system = false;
            const UINT64 n = LedgerBytes(device, r, system);
            bytes[system ? LedgerSystem : category] += static_cast<double>(n);
        };
        // full size
        add(LedgerRtFull, b.depth12.Get());
        add(LedgerRtFull, b.mask12.Get());
        add(LedgerRtFull, b.lightMask12.Get());
        add(LedgerRtFull, b.lightRaw12.Get());
        // half size
        for (int i = 0; i < 2; i++)
        {
            add(LedgerRtFull, b.lightHistory12[i].Get());
            add(LedgerRtHalf, b.aoHistory12[i].Get());
            add(LedgerRtHalf, b.giHistory12[i].Get());
            add(LedgerRtHalf, b.reflHistory12[i].Get());
            add(LedgerRtHalf, b.fogHistory12[i].Get());
            add(LedgerRtHalf, b.manyHistory12[i].Get());
            add(LedgerReservoirs, b.giReservoirs12[i].Get());
            add(LedgerReservoirs, b.diReservoirs12[i].Get());
        }
        for (ID3D12Resource* r : {b.aoRaw12.Get(), b.ao12.Get(), b.roomAo12.Get(), b.giRaw12.Get(), b.gi12.Get(), b.reflRaw12.Get(), b.refl12.Get(),
                                  b.fog12.Get(), b.many12.Get(), b.motion12.Get(), b.surfaceNormals12.Get()})
            add(LedgerRtHalf, r);
        add(LedgerSkin, b.skinTrans12.Get());
        add(LedgerSkin, b.skinScatter12.Get());
        add(LedgerSkin, b.skinScatterHistory12[0].Get());
        add(LedgerSkin, b.skinScatterHistory12[1].Get());
        add(LedgerSkin, b.characterSmoothness12.Get()); // the skin line: the copy of the skin's smoothness (the same memory as characterSmoothness11)
        // fixed
        for (ID3D12Resource* r : {b.output12.Get(), b.badge12.Get(), b.probeRays12.Get(), b.probeIrradiance12.Get(), b.probeDistance12.Get(),
                                  b.probeState12.Get(), b.probeIrradianceCopy12.Get(), b.probeDistanceCopy12.Get(), b.cloudMaps12.Get(),
                                  b.emitterPower12.Get(), b.counters.Get(), b.countersZero.Get(), b.countersReadback.Get(), b.timestampReadback.Get(),
                                  b.testVertices.Get(), b.testBlas.Get(), b.testBlasScratch.Get(), b.pyramidVertices.Get(), b.pyramidIndices.Get(),
                                  b.pyramidBlas.Get(), b.pyramidBlasScratch.Get(), b.shaderTable.Get()})
            add(LedgerFixed, r);
        for (UINT s = 0; s < FrameSlots; s++)
            for (ID3D12Resource* r : {b.constants[s].Get(), b.instances[s].Get(), b.records[s].Get(), b.paletteUpload[s].Get(), b.emitters[s].Get()})
                add(LedgerFixed, r);
        // acceleration structures, skinning, the meshes' own buffers (uploads go to system memory)
        add(LedgerAs, b.tlas.Get());
        add(LedgerAs, b.tlasScratch.Get());
        for (const auto& entry : b.meshes)
        {
            const GpuMesh& m = entry.second;
            add(LedgerAs, m.blas.Get());
            add(LedgerAs, m.scratch.Get());
            for (ID3D12Resource* r : {m.skinRest.Get(), m.skinInfluences.Get(), m.skinSlots.Get(), m.skinOut.Get(), m.skinPrev.Get()})
                add(LedgerSkinning, r);
            for (UINT s = 0; s < FrameSlots; s++)
                add(LedgerSkinning, m.vertexUpload[s].Get());
            for (ID3D12Resource* r : {m.indexUpload.Get(), m.uvUpload.Get(), m.uv1Upload.Get(), m.positionUpload.Get(), m.prevPositionUpload.Get()})
                add(LedgerSkinning, r);
        }
        for (const auto& entry : b.omms)
            for (ID3D12Resource* r : {entry.second.array.Get(), entry.second.scratch.Get(), entry.second.input.Get(), entry.second.descs.Get(),
                                      entry.second.indices.Get()})
                add(LedgerOmm, r);
        int copies = 0;
        for (const auto* map : {&b.alphaTextures, &b.colorTextures, &b.lightmapTextures})
            for (const auto& entry : *map)
            {
                add(LedgerTexCopies, entry.second.texture12.Get());
                add(LedgerTexCopies, entry.second.readback.Get());
                copies++;
            }
        // the views kept after a resize hold their old shared textures (D3D11 only now)
        int leaked = 0;
        for (const auto* list : {&b.retiredLightMaskViews, &b.retiredReflViews, &b.retiredGiViews, &b.retiredAoViews})
            for (const auto& view : *list)
            {
                bytes[LedgerLeakedViews] += static_cast<double>(LedgerViewBytes(view.Get()));
                leaked++;
            }
        // released, waiting for the GPU
        for (const auto& r : b.pendingGarbage)
            add(LedgerGarbage, r.Get());
        for (const auto& entry : b.garbage)
            add(LedgerGarbage, entry.second.Get());
        // other modules' own (RTB_TrackMemory)
        for (int i = 0; i < LedgerCount; i++)
            bytes[i] += static_cast<double>(std::max<long long>(g_ledgerExternal[i].load(), 0));
        std::lock_guard<std::mutex> lock(g_ledgerMutex);
        for (int i = 0; i < LedgerCount; i++)
            g_ledgerMb[i] = bytes[i] / 1048576.0;
        g_ledgerCounts[0] = static_cast<int>(b.meshes.size());
        g_ledgerCounts[1] = copies;
        g_ledgerCounts[2] = leaked;
        g_ledgerCounts[3] = static_cast<int>(b.pendingGarbage.size() + b.garbage.size());
        g_ledgerAt = now;
    }

    UINT TakeSlot(std::vector<UINT>& freeSlots)
    {
        if (freeSlots.empty())
            return NoSlot;
        const UINT slot = freeSlots.back();
        freeSlots.pop_back();
        return slot;
    }

    // a slot is reused only once the frames that may still read its descriptor are done
    void GiveSlotBack(Bridge& b, bool textureSlot, UINT& slot)
    {
        if (slot != NoSlot)
            b.pendingSlots.emplace_back(textureSlot, slot);
        slot = NoSlot;
    }

    // CPU wait for a fence value, bounded: a hung GPU must not freeze the game's render thread forever
    bool WaitForFence(Bridge& b, UINT64 value)
    {
        if (b.fence12->GetCompletedValue() >= value)
            return true;
        CHECK(b.fence12->SetEventOnCompletion(value, b.fenceEvent));
        if (WaitForSingleObject(b.fenceEvent, MaxWaitMs) != WAIT_OBJECT_0)
        {
            Log("GPU did not reach fence value %llu within %u ms (device removed: 0x%08X)", value, static_cast<unsigned>(MaxWaitMs),
                static_cast<unsigned>(b.dev12->GetDeviceRemovedReason()));
            return false;
        }
        return true;
    }

    // Every frame leaves a GPU-side wait in the game's D3D11 context for the fence value the D3D12 queue signals after
    // the trace. If the D3D12 side fails (device removed, a hung queue, an error between the two), that value would
    // never come and the game's rendering would stall behind it: raise the fence from the CPU to everything ever
    // queued, so all such waits are released. Called whenever the bridge stops.
    void ReleaseWaiters(Bridge& b)
    {
        if (!b.fence12 || b.fenceValue == 0)
            return;
        if (b.fence12->GetCompletedValue() < b.fenceValue)
        {
            HRESULT hr = b.fence12->Signal(b.fenceValue);
            Log("released pending GPU waits up to fence value %llu (0x%08X)", b.fenceValue, static_cast<unsigned>(hr));
        }
    }

    D3D12_CPU_DESCRIPTOR_HANDLE HeapSlot(Bridge& b, UINT index)
    {
        D3D12_CPU_DESCRIPTOR_HANDLE handle = b.heap->GetCPUDescriptorHandleForHeapStart();
        handle.ptr += static_cast<SIZE_T>(index) * b.descriptorSize;
        return handle;
    }

    // ---- init pieces

    // 2026-11-13 (a live test with keep-across-maps off: DLSS gone at the fifth bridge start): the D3D12 device is
    // kept across bridge restarts; everything made on it (queue, heaps, pipelines, every resource) is still made afresh by
    // each bridge and released by its Stop. Streamline binds DLSS to the first device it is given and refuses another
    // (slSetD3DDevice: eErrorInvalidIntegration, "plugins already initialized but could be using the wrong device"), and its
    // shutdown, the only way to start it again, crashed inside Streamline (see Upscale.h). A device that was removed or hung
    // is let go here and a new one made: DLSS then stays off for the session (the managed side renders natively)
    ComPtr<ID3D12Device5> g_keptDevice;
    LUID g_keptDeviceLuid = {};
    int g_keptDeviceDebugLevel = -1;
    std::atomic<int> g_deviceGeneration{0}; // a new number for every device actually created (Streamline compares it)

    bool CreateDevices(Bridge& b, std::string& adapterName, D3D12_RAYTRACING_TIER& tier)
    {
        auto* unityResource = static_cast<ID3D11Resource*>(g_unityTexture.load());
        if (!unityResource)
        {
            Log("no Unity texture pointer was set (RTB_SetUnityTexture)");
            return false;
        }
        ComPtr<ID3D11Device> device;
        unityResource->GetDevice(&device);
        if (!device)
        {
            Log("the Unity texture has no D3D11 device");
            return false;
        }
        // ID3D11Device5 (shared fences) needs Windows 10 1703+; ID3D11DeviceContext4 for Signal / Wait
        CHECK(device.As(&b.dev11));
        ComPtr<ID3D11DeviceContext> context;
        b.dev11->GetImmediateContext(&context);
        CHECK(context.As(&b.ctx11));
        CHECK(context.As(&b.ctx11v1));

        // the D3D12 device goes on the GPU the game renders with
        ComPtr<IDXGIDevice> dxgiDevice;
        CHECK(device.As(&dxgiDevice));
        ComPtr<IDXGIAdapter> adapter11;
        CHECK(dxgiDevice->GetAdapter(&adapter11));
        DXGI_ADAPTER_DESC adapterDesc = {};
        CHECK(adapter11->GetDesc(&adapterDesc));
        adapterName = Utf8(adapterDesc.Description);
        {
            std::lock_guard<std::mutex> lock(g_memoryMutex);
            g_memoryAdapter11.Reset();
            adapter11.As(&g_memoryAdapter11); // may fail on a system without IDXGIAdapter3: then its figures read -1
        }

        ComPtr<IDXGIFactory4> factory;
        CHECK(CreateDXGIFactory2(0, IID_PPV_ARGS(&factory)));
        ComPtr<IDXGIAdapter1> adapter12;
        CHECK(factory->EnumAdapterByLuid(adapterDesc.AdapterLuid, IID_PPV_ARGS(&adapter12)));
        // 0.8.8: Windows' device-removed diagnostics (DRED): the command lists' last operations and the page fault, logged if
        // the GPU ever takes the device away (0.8.7 lost it once entering a map, with nothing to say why)
        {
            ComPtr<ID3D12DeviceRemovedExtendedDataSettings> dred;
            if (SUCCEEDED(D3D12GetDebugInterface(IID_PPV_ARGS(&dred))))
            {
                dred->SetAutoBreadcrumbsEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
                dred->SetPageFaultEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
                // 2026-12-12: the marks in the command lists (MarkList) kept with them
                ComPtr<ID3D12DeviceRemovedExtendedDataSettings1> contexts;
                if (SUCCEEDED(dred.As(&contexts)))
                    contexts->SetBreadcrumbContextEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
            }
        }
        // 2026-11-12 (the studio's GPU hangs): a test run's D3D12 debug layer, by the environment the game starts with -
        // KKSRT_D3D12_DEBUG=1 the debug layer, 2 also GPU-based validation (much slower) - its messages into this log. Never
        // set for players (the render bot's scripts set it for one session)
        int debugLevel = 0;
        {
            char value[8] = {};
            if (GetEnvironmentVariableA("KKSRT_D3D12_DEBUG", value, sizeof(value)) > 0)
                debugLevel = value[0] - '0';
            if (debugLevel > 0)
            {
                ComPtr<ID3D12Debug1> debug;
                if (SUCCEEDED(D3D12GetDebugInterface(IID_PPV_ARGS(&debug))))
                {
                    debug->EnableDebugLayer();
                    if (debugLevel >= 2)
                        debug->SetEnableGPUBasedValidation(TRUE);
                    Log("D3D12 debug layer on%s (KKSRT_D3D12_DEBUG=%d, a test run)", debugLevel >= 2 ? " with GPU-based validation" : "", debugLevel);
                }
                else
                {
                    Log("D3D12 debug layer asked for (KKSRT_D3D12_DEBUG) but not installed (Windows' Graphics Tools)");
                    debugLevel = 0;
                }
            }
        }
        // 2026-11-13 (the route with the device kept: one hang, the keep path's signature - the TLAS built, then the second
        // ray dispatch, about 40 s after a restart): a new device per bridge start again, as before; DLSS then runs on the
        // first bridge only (Streamline takes no second device) and the game renders natively after it. Kept only for test
        // runs: KKSRT_KEEP_DEVICE=1
        bool keepDevice = false;
        {
            char value[8] = {};
            keepDevice = GetEnvironmentVariableA("KKSRT_KEEP_DEVICE", value, sizeof(value)) > 0 && value[0] == '1';
        }
        if (!keepDevice)
            g_keptDevice.Reset();
        bool reused = false;
        if (g_keptDevice)
        {
            const bool sameAdapter = memcmp(&g_keptDeviceLuid, &adapterDesc.AdapterLuid, sizeof(LUID)) == 0;
            const bool removed = DeviceRemoved(g_keptDevice.Get());
            if (sameAdapter && !removed && g_keptDeviceDebugLevel == debugLevel)
            {
                b.dev12 = g_keptDevice;
                reused = true;
                Log("D3D12 device: the one from the last bridge start kept (device %d; everything on it made afresh)",
                    g_deviceGeneration.load());
            }
            else
            {
                Log("D3D12 device: the kept one let go (%s); a new one made", removed ? "it was removed" : !sameAdapter ? "the game is on another adapter" :
                                                                              "the debug layer setting changed");
                g_keptDevice.Reset();
            }
        }
        const HRESULT created = reused ? S_OK : D3D12CreateDevice(adapter12.Get(), D3D_FEATURE_LEVEL_12_0, IID_PPV_ARGS(&b.dev12));
        if (SUCCEEDED(created) && !reused)
        {
            // 2026-11-13: D3D12 hands back the existing device of an adapter while anything still holds it (Streamline does,
            // from slSetD3DDevice on). 2026-11-14 (review): told by a tag the device carries (SetPrivateData), not by its address
            // - a freed device's address came back for a new one, and every successful create counted as a new generation
            static const GUID DeviceTag = {0x6b1d2f4e, 0x3c5a, 0x4e7b, {0x9a, 0x21, 0x5c, 0x7d, 0x0e, 0x31, 0x84, 0x6f}};
            int tag = 0;
            UINT tagSize = sizeof(tag);
            const bool held = SUCCEEDED(b.dev12->GetPrivateData(DeviceTag, &tagSize, &tag)) && tagSize == sizeof(tag);
            if (!held)
            {
                tag = g_deviceGeneration.load() + 1;
                b.dev12->SetPrivateData(DeviceTag, sizeof(tag), &tag);
                g_deviceGeneration = tag;
            }
            Log("D3D12 device %p, device %d (%s)", static_cast<void*>(b.dev12.Get()), tag,
                held ? "the same object as an earlier start's: something still held it" : "a new object");
            if (keepDevice)
                g_keptDevice = b.dev12;
            g_keptDeviceLuid = adapterDesc.AdapterLuid;
            g_keptDeviceDebugLevel = debugLevel;
        }
        if (FAILED(created))
        {
            // 2026-11-13 (FailureKind): only a hard "cannot" counts as unsupported. A device removed or reset while the card
            // recovers from a hang, or memory exhausted, can pass, and is retried a few times like any other start failure
            const bool cannot = created == DXGI_ERROR_UNSUPPORTED || created == E_NOINTERFACE;
            // 2026-11-13 (the route's hang, and a live session's log): for some seconds after a TDR the card answers every new
            // device with DEVICE_HUNG / REMOVED / RESET. Counted as start failures (3 s apart, 3 tries) they switched the ray
            // tracing off for the session 9 s after the hang; they are the device loss still going on, and take its backoff
            const bool recovering = created == DXGI_ERROR_DEVICE_HUNG || created == DXGI_ERROR_DEVICE_REMOVED ||
                                    created == DXGI_ERROR_DEVICE_RESET;
            Log("D3D12CreateDevice on %s at feature level 12_0 failed: 0x%08X (%s)", adapterName.c_str(), static_cast<unsigned>(created),
                cannot ? "this adapter has no D3D12 at that level" : recovering ? "the card is still recovering from a lost device" :
                                                                                  "possibly transient");
            g_failureKind = cannot ? FailUnsupported : recovering ? FailDeviceLost : FailInit;
            // 2026-12-12: it can also be the dead device itself, handed back because Streamline still holds it: let go, the next
            // try makes a new one (nothing to do when Streamline is not up)
            if (recovering)
            {
                g_keptDevice.Reset();
                DlssDeviceLost();
            }
            return false;
        }
        if (debugLevel > 0 && !reused) // a kept device has its callback already
        {
            ComPtr<ID3D12InfoQueue1> queue1;
            if (SUCCEEDED(b.dev12.As(&queue1)))
            {
                DWORD cookie = 0;
                queue1->RegisterMessageCallback(
                    [](D3D12_MESSAGE_CATEGORY, D3D12_MESSAGE_SEVERITY severity, D3D12_MESSAGE_ID id, LPCSTR text, void*) {
                        static std::atomic<int> logged{0};
                        if (severity <= D3D12_MESSAGE_SEVERITY_WARNING && logged.fetch_add(1) < 400)
                            Log("D3D12 %s %d: %s", severity <= D3D12_MESSAGE_SEVERITY_ERROR ? "ERROR" : "warning", static_cast<int>(id), text ? text : "");
                    },
                    D3D12_MESSAGE_CALLBACK_FLAG_NONE, nullptr, &cookie);
            }
            else
                Log("D3D12 debug layer: no ID3D12InfoQueue1 (the messages go to a debugger only)");
        }
        // 0.9.56: kept for RTB_GetMemoryStats (how much video and system memory this process's D3D12 uses)
        {
            std::lock_guard<std::mutex> lock(g_memoryMutex);
            adapter12.As(&g_memoryAdapter);
        }

        D3D12_FEATURE_DATA_D3D12_OPTIONS5 options5 = {};
        const HRESULT queried = b.dev12->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS5, &options5, sizeof(options5));
        if (FAILED(queried))
        {
            // 2026-11-13: a runtime or driver too old to answer the ray tracing query has no DXR (FailureKind)
            Log("the ray tracing feature query failed: 0x%08X (%s): no ray tracing on this system", static_cast<unsigned>(queried),
                adapterName.c_str());
            g_failureKind = DeviceRemoved(b.dev12.Get()) ? FailInit : FailUnsupported;
            return false;
        }
        tier = options5.RaytracingTier;
        // 1.1: the shader library is lib_6_5 (GeometryIndex() in the any-hit shader)
        if (tier < D3D12_RAYTRACING_TIER_1_1)
        {
            Log("%s has no DXR 1.1 support (raytracing tier %d)", adapterName.c_str(), static_cast<int>(tier));
            g_failureKind = FailUnsupported; // 2026-11-13: nothing to retry (FailureKind)
            return false;
        }
        // 0.9.78: DXR 1.2: opacity micromaps for the cut-out geometry (baked on a worker thread)
        b.ommSupported = tier >= D3D12_RAYTRACING_TIER_1_2;
        if (b.ommSupported)
            b.baker = std::make_unique<omm::Baker>();
        Log("opacity micromaps: %s", b.ommSupported ? "supported (DXR 1.2)" : "not supported (DXR below 1.2): the any-hit shader does all the cutting");
        b.normals = std::make_unique<meshnormals::Worker>(); // 0.10.71

        D3D12_COMMAND_QUEUE_DESC queueDesc = {};
        queueDesc.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
        CHECK(b.dev12->CreateCommandQueue(&queueDesc, IID_PPV_ARGS(&b.queue)));
        for (UINT i = 0; i < FrameSlots; i++)
            CHECK(b.dev12->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&b.allocators[i])));
        // created closed
        CHECK(b.dev12->CreateCommandList1(0, D3D12_COMMAND_LIST_TYPE_DIRECT, D3D12_COMMAND_LIST_FLAG_NONE, IID_PPV_ARGS(&b.list)));
        return true;
    }

    // A texture both devices use: created by D3D11 with an NT shared handle, opened by D3D12 (the other direction
    // failed, see the top of the file), plus a D3D11 view Unity or the composite reads it with
    bool CreateSharedTexture(Bridge& b, UINT width, UINT height, DXGI_FORMAT format, UINT bindFlags, ComPtr<ID3D11Texture2D>& texture11,
                             ComPtr<ID3D12Resource>& texture12, ComPtr<ID3D11ShaderResourceView>* view)
    {
        D3D11_TEXTURE2D_DESC desc = {};
        desc.Width = width;
        desc.Height = height;
        desc.MipLevels = 1;
        desc.ArraySize = 1;
        desc.Format = format;
        desc.SampleDesc.Count = 1;
        desc.Usage = D3D11_USAGE_DEFAULT;
        desc.BindFlags = bindFlags;
        desc.MiscFlags = D3D11_RESOURCE_MISC_SHARED | D3D11_RESOURCE_MISC_SHARED_NTHANDLE;
        CHECK(b.dev11->CreateTexture2D(&desc, nullptr, &texture11));
        ComPtr<IDXGIResource1> shared;
        CHECK(texture11.As(&shared));
        HANDLE handle = nullptr;
        CHECK(shared->CreateSharedHandle(nullptr, DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE, nullptr, &handle));
        HRESULT hr = b.dev12->OpenSharedHandle(handle, IID_PPV_ARGS(&texture12));
        CloseHandle(handle);
        CHECK(hr);
        if (view)
            CHECK(b.dev11->CreateShaderResourceView(texture11.Get(), nullptr, view->ReleaseAndGetAddressOf()));
        return true;
    }

#include "Upscale.h" // 2026-11-11: super resolution (FSR 3.1, DLSS through Streamline) on our D3D12 device
#include "TexCompress.h" // 2026-11-12: card textures compressed to BC7 on the game's D3D11 device

    void WriteUav(Bridge& b, ID3D12Resource* resource, DXGI_FORMAT format, UINT slot)
    {
        D3D12_UNORDERED_ACCESS_VIEW_DESC uav = {};
        uav.Format = format;
        uav.ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D;
        b.dev12->CreateUnorderedAccessView(resource, nullptr, &uav, HeapSlot(b, slot));
    }

    void WriteSrv(Bridge& b, ID3D12Resource* resource, DXGI_FORMAT format, UINT slot)
    {
        D3D12_SHADER_RESOURCE_VIEW_DESC srv = {};
        srv.Format = format;
        srv.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
        srv.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
        srv.Texture2D.MipLevels = 1;
        b.dev12->CreateShaderResourceView(resource, &srv, HeapSlot(b, slot));
    }

    // a ByteAddressBuffer view of a buffer (null: an empty view, valid to have in the heap)
    void WriteRawSrv(Bridge& b, ID3D12Resource* buffer, UINT64 bytes, UINT slot)
    {
        D3D12_SHADER_RESOURCE_VIEW_DESC srv = {};
        srv.Format = DXGI_FORMAT_R32_TYPELESS;
        srv.ViewDimension = D3D12_SRV_DIMENSION_BUFFER;
        srv.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
        srv.Buffer.NumElements = buffer ? static_cast<UINT>(bytes / 4) : 1;
        srv.Buffer.Flags = D3D12_BUFFER_SRV_FLAG_RAW;
        b.dev12->CreateShaderResourceView(buffer, &srv, HeapSlot(b, slot));
    }

    bool CreateCompositeObjects(Bridge& b)
    {
        // a context state of our own: SwapDeviceContextState hands Unity's state back exactly as it was
        const D3D_FEATURE_LEVEL level = b.dev11->GetFeatureLevel();
        ComPtr<ID3D11Device1> device1;
        CHECK(b.dev11.As(&device1));
        CHECK(device1->CreateDeviceContextState(0, &level, 1, D3D11_SDK_VERSION, __uuidof(ID3D11Device1), nullptr, &b.compositeState));
        CHECK(b.dev11->CreateVertexShader(g_CompositeVS, sizeof(g_CompositeVS), nullptr, &b.compositeVs));
        CHECK(b.dev11->CreatePixelShader(g_CompositePS, sizeof(g_CompositePS), nullptr, &b.compositePs));
        D3D11_BLEND_DESC blend = {};
        blend.RenderTarget[0].BlendEnable = TRUE;
        blend.RenderTarget[0].SrcBlend = D3D11_BLEND_ONE;
        blend.RenderTarget[0].DestBlend = D3D11_BLEND_ONE;
        blend.RenderTarget[0].BlendOp = D3D11_BLEND_OP_MIN;
        blend.RenderTarget[0].SrcBlendAlpha = D3D11_BLEND_ONE;
        blend.RenderTarget[0].DestBlendAlpha = D3D11_BLEND_ONE;
        blend.RenderTarget[0].BlendOpAlpha = D3D11_BLEND_OP_MIN;
        blend.RenderTarget[0].RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
        CHECK(b.dev11->CreateBlendState(&blend, &b.blendMin));
        blend.RenderTarget[0].BlendEnable = FALSE;
        CHECK(b.dev11->CreateBlendState(&blend, &b.blendReplace));
        // 0.6.3: image * our factor, alpha kept
        blend.RenderTarget[0].BlendEnable = TRUE;
        blend.RenderTarget[0].SrcBlend = D3D11_BLEND_ZERO;
        blend.RenderTarget[0].DestBlend = D3D11_BLEND_SRC_COLOR;
        blend.RenderTarget[0].BlendOp = D3D11_BLEND_OP_ADD;
        blend.RenderTarget[0].SrcBlendAlpha = D3D11_BLEND_ZERO;
        blend.RenderTarget[0].DestBlendAlpha = D3D11_BLEND_ONE;
        blend.RenderTarget[0].BlendOpAlpha = D3D11_BLEND_OP_ADD;
        CHECK(b.dev11->CreateBlendState(&blend, &b.blendMultiply));
        CHECK(b.dev11->CreatePixelShader(g_RoomAOPS, sizeof(g_RoomAOPS), nullptr, &b.roomAoPs));
        CHECK(b.dev11->CreatePixelShader(g_CopyPS, sizeof(g_CopyPS), nullptr, &b.copyPs));
        D3D11_RASTERIZER_DESC raster = {};
        raster.FillMode = D3D11_FILL_SOLID;
        raster.CullMode = D3D11_CULL_NONE;
        raster.DepthClipEnable = TRUE;
        CHECK(b.dev11->CreateRasterizerState(&raster, &b.raster));
        D3D11_DEPTH_STENCIL_DESC depth = {};
        depth.DepthEnable = FALSE;
        depth.DepthWriteMask = D3D11_DEPTH_WRITE_MASK_ZERO;
        depth.DepthFunc = D3D11_COMPARISON_ALWAYS;
        CHECK(b.dev11->CreateDepthStencilState(&depth, &b.noDepth));
        D3D11_BUFFER_DESC constants = {};
        constants.ByteWidth = 16;
        constants.Usage = D3D11_USAGE_DEFAULT;
        constants.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        CHECK(b.dev11->CreateBuffer(&constants, nullptr, &b.compositeConstants));
        // the texture alpha copies: a pixel shader and a trilinear sampler (Sample() picks the mip for the smaller copy)
        CHECK(b.dev11->CreatePixelShader(g_AlphaPS, sizeof(g_AlphaPS), nullptr, &b.alphaPs));
        constants.ByteWidth = 32;
        CHECK(b.dev11->CreateBuffer(&constants, nullptr, &b.alphaConstants));
        constants.ByteWidth = 112;
        CHECK(b.dev11->CreateBuffer(&constants, nullptr, &b.copyConstants));
        D3D11_SAMPLER_DESC sampler = {};
        sampler.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
        sampler.AddressU = sampler.AddressV = sampler.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
        sampler.MaxLOD = D3D11_FLOAT32_MAX;
        sampler.ComparisonFunc = D3D11_COMPARISON_NEVER;
        CHECK(b.dev11->CreateSamplerState(&sampler, &b.linearSampler));
        return true;
    }

    bool CreateSharedObjects(Bridge& b)
    {
        // fence
        CHECK(b.dev12->CreateFence(0, D3D12_FENCE_FLAG_SHARED, IID_PPV_ARGS(&b.fence12)));
        HANDLE fenceHandle = nullptr;
        CHECK(b.dev12->CreateSharedHandle(b.fence12.Get(), nullptr, GENERIC_ALL, nullptr, &fenceHandle));
        HRESULT hr = b.dev11->OpenSharedFence(fenceHandle, IID_PPV_ARGS(&b.fence11));
        CloseHandle(fenceHandle);
        CHECK(hr);
        b.fenceEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        if (!b.fenceEvent)
        {
            Log("CreateEvent failed: %lu", GetLastError());
            return false;
        }

        // the preview and the badge: written by DispatchRays (UAV), read by Unity through D3D11 shader resource views
        const UINT bind = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS;
        if (!CreateSharedTexture(b, b.width, b.height, DXGI_FORMAT_R8G8B8A8_UNORM, bind, b.output11, b.output12, &b.outputSrv) ||
            !CreateSharedTexture(b, BadgeSize, BadgeSize, DXGI_FORMAT_R8G8B8A8_UNORM, bind, b.badge11, b.badge12, &b.badgeSrv))
            return false;

        D3D12_DESCRIPTOR_HEAP_DESC heapDesc = {};
        heapDesc.Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
        heapDesc.NumDescriptors = HeapCount;
        heapDesc.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
        CHECK(b.dev12->CreateDescriptorHeap(&heapDesc, IID_PPV_ARGS(&b.heap)));
        b.descriptorSize = b.dev12->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        WriteUav(b, b.output12.Get(), DXGI_FORMAT_R8G8B8A8_UNORM, HeapOutput);
        WriteUav(b, b.badge12.Get(), DXGI_FORMAT_R8G8B8A8_UNORM, HeapBadge);
        // null views until the game's depth arrives (never read before that: the shadow pass only runs with them)
        WriteUav(b, nullptr, DXGI_FORMAT_R8_UNORM, HeapMask);
        WriteSrv(b, nullptr, DXGI_FORMAT_R32_FLOAT, HeapDepth);
        WriteUav(b, nullptr, DXGI_FORMAT_R8G8B8A8_UNORM, HeapLightMask);
        WriteUav(b, nullptr, DXGI_FORMAT_R8G8B8A8_UNORM, HeapLightRaw);
        WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapLightHistory);
        WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapLightHistory + 1);
        WriteUav(b, nullptr, DXGI_FORMAT_R8_UNORM, HeapAORaw);
        WriteUav(b, nullptr, DXGI_FORMAT_R8_UNORM, HeapAO);
        WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapAOHistory);
        WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapAOHistory + 1);
        WriteUav(b, nullptr, DXGI_FORMAT_R8G8_UNORM, HeapRoomAO);
        for (UINT i = 0; i < 4; i++)
            WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapGIRaw + i);
        for (UINT i = 0; i < 4; i++)
            WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapReflRaw + i);
        for (UINT i = 0; i < 3; i++)
            WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapManyLight + i); // 0.10.29
        WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapMotion); // 0.10.42
        WriteUav(b, nullptr, DXGI_FORMAT_R32_UINT, HeapSurfaceNormals);   // 0.10.43
        WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapSkinTrans); // stage 2 (the skin line)
        for (UINT i = 0; i < 3; i++)
            WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapSkinScatter + i); // 2026-12-13
        WriteSrv(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapCharacterSmoothness); // stage 2
        WriteUav(b, nullptr, DXGI_FORMAT_R16G16_FLOAT, HeapScreenMotion); // 2026-11-11: super resolution's motion vectors
        // 0.9.2: the probe volume's textures (fixed size); failing leaves only the probes off
        {
            D3D12_HEAP_PROPERTIES heap = {};
            heap.Type = D3D12_HEAP_TYPE_DEFAULT;
            struct ProbeTexture
            {
                ComPtr<ID3D12Resource>* target;
                UINT width, height;
                DXGI_FORMAT format;
                UINT slot;
            } probeTextures[4] = {{&b.probeRays12, ProbeRaysPer, ProbeCount, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapProbeRays},
                                  {&b.probeIrradiance12, ProbeTilesPerRow * ProbeIrradianceTile, ProbeCount / ProbeTilesPerRow * ProbeIrradianceTile,
                                   DXGI_FORMAT_R16G16B16A16_FLOAT, HeapProbeIrradiance},
                                  {&b.probeDistance12, ProbeTilesPerRow * ProbeDistanceTile, ProbeCount / ProbeTilesPerRow * ProbeDistanceTile,
                                   DXGI_FORMAT_R16G16_FLOAT, HeapProbeDistance},
                                  {&b.probeState12, ProbeCount, 1, DXGI_FORMAT_R32G32B32A32_UINT, HeapProbeState}};
            bool probesMade = true;
            for (ProbeTexture& t : probeTextures)
            {
                D3D12_RESOURCE_DESC desc = {};
                desc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
                desc.Width = t.width;
                desc.Height = t.height;
                desc.DepthOrArraySize = 1;
                desc.MipLevels = 1;
                desc.Format = t.format;
                desc.SampleDesc.Count = 1;
                desc.Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
                if (FAILED(b.dev12->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, nullptr,
                                                            IID_PPV_ARGS(t.target->ReleaseAndGetAddressOf()))))
                    probesMade = false;
            }
            for (ProbeTexture& t : probeTextures)
                WriteUav(b, probesMade ? t.target->Get() : nullptr, t.format, t.slot);
            // 0.10.18: the copies the hits read (shader resources, filtered); failing leaves the probes off
            for (int k = 0; k < 2 && probesMade; k++)
            {
                ProbeTexture& t = probeTextures[1 + k];
                ComPtr<ID3D12Resource>& copy = k == 0 ? b.probeIrradianceCopy12 : b.probeDistanceCopy12;
                D3D12_RESOURCE_DESC desc = {};
                desc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
                desc.Width = t.width;
                desc.Height = t.height;
                desc.DepthOrArraySize = 1;
                desc.MipLevels = 1;
                desc.Format = t.format;
                desc.SampleDesc.Count = 1;
                if (FAILED(b.dev12->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, nullptr,
                                                            IID_PPV_ARGS(copy.ReleaseAndGetAddressOf()))))
                    probesMade = false;
            }
            WriteSrv(b, probesMade ? b.probeIrradianceCopy12.Get() : nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapProbeViews);
            WriteSrv(b, probesMade ? b.probeDistanceCopy12.Get() : nullptr, DXGI_FORMAT_R16G16_FLOAT, HeapProbeViews + 1);
            if (!probesMade)
            {
                Log("probe volume textures could not be created: the probes stay off");
                for (ProbeTexture& t : probeTextures)
                    t.target->Reset();
                b.probeIrradianceCopy12.Reset();
                b.probeDistanceCopy12.Reset();
            }
        }
        // the alpha textures and mesh buffers: null views in every slot until used, all slots free
        b.freeTextureSlots.reserve(MaxAlphaTextures);
        for (UINT i = 0; i < MaxAlphaTextures; i++)
        {
            WriteSrv(b, nullptr, DXGI_FORMAT_R8_UNORM, HeapTextures + i);
            b.freeTextureSlots.push_back(MaxAlphaTextures - 1 - i);
        }
        b.freeMeshSlots.reserve(MaxMeshSlots);
        for (UINT i = 0; i < MaxMeshSlots; i++)
        {
            WriteRawSrv(b, nullptr, 0, HeapMeshIndices + i);
            WriteRawSrv(b, nullptr, 0, HeapMeshUVs + i);
            WriteRawSrv(b, nullptr, 0, HeapMeshUV1s + i);
            WriteRawSrv(b, nullptr, 0, HeapMeshPositions + i);
            WriteRawSrv(b, nullptr, 0, HeapMeshPrevPositions + i); // 0.10.42
            b.freeMeshSlots.push_back(MaxMeshSlots - 1 - i);
        }
        return CreateCompositeObjects(b);
    }

    bool CreatePipeline(Bridge& b)
    {
        // global root signature: [0] table u0-u2 + t1 + the alpha textures (space1) + mesh indices (space2) + mesh UVs
        // (space3) + u4-u7 occlusion and its history (0.6.0 / 0.6.1), [1] t0 acceleration structure (root SRV), [2] b0 frame constants (root CBV),
        // [3] u3 orientation counters (root UAV), [4] t2 geometry records (root SRV); s0 a static linear wrap sampler
        D3D12_DESCRIPTOR_RANGE ranges[19] = {};
        ranges[0].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_UAV;
        ranges[0].NumDescriptors = 3;
        ranges[0].BaseShaderRegister = 0;
        ranges[0].OffsetInDescriptorsFromTableStart = HeapOutput;
        ranges[1].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV;
        ranges[1].NumDescriptors = 1;
        ranges[1].BaseShaderRegister = 1;
        ranges[1].OffsetInDescriptorsFromTableStart = HeapDepth;
        ranges[2].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV;
        ranges[2].NumDescriptors = MaxAlphaTextures;
        ranges[2].RegisterSpace = 1;
        ranges[2].OffsetInDescriptorsFromTableStart = HeapTextures;
        ranges[3].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV;
        ranges[3].NumDescriptors = MaxMeshSlots;
        ranges[3].RegisterSpace = 2;
        ranges[3].OffsetInDescriptorsFromTableStart = HeapMeshIndices;
        ranges[4].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV;
        ranges[4].NumDescriptors = MaxMeshSlots;
        ranges[4].RegisterSpace = 3;
        ranges[4].OffsetInDescriptorsFromTableStart = HeapMeshUVs;
        ranges[5].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_UAV;
        ranges[5].NumDescriptors = 24; // u4-u12: occlusion, after the blur, history x2, the room's occlusion, indirect light x4 (0.6.6),
                                       // u13 the main lights' visibility (0.8.0), u14-u17 reflections (0.9.1), u18-u21 probes (0.9.2),
                                       // u22-u24 the lights' visibility before its history and the history (0.9.67),
                                       // u25-u27 the air's light: history x2, the result (0.10.13)
        ranges[5].BaseShaderRegister = 4;
        ranges[5].OffsetInDescriptorsFromTableStart = HeapAORaw;
        // 0.6.6: the texture slots again as float4 (colour and lightmap copies, space4), uv1 per mesh slot (space6)
        ranges[6].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV;
        ranges[6].NumDescriptors = MaxAlphaTextures;
        ranges[6].RegisterSpace = 4;
        ranges[6].OffsetInDescriptorsFromTableStart = HeapTextures;
        ranges[7].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV;
        ranges[7].NumDescriptors = MaxMeshSlots;
        ranges[7].RegisterSpace = 6;
        ranges[7].OffsetInDescriptorsFromTableStart = HeapMeshUV1s;
        // 0.7.1: positions per mesh slot (space7)
        ranges[8].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV;
        ranges[8].NumDescriptors = MaxMeshSlots;
        ranges[8].RegisterSpace = 7;
        ranges[8].OffsetInDescriptorsFromTableStart = HeapMeshPositions;
        // 0.10.18: the probes' copies (space8)
        ranges[9].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV;
        ranges[9].NumDescriptors = 2;
        ranges[9].RegisterSpace = 8;
        ranges[9].OffsetInDescriptorsFromTableStart = HeapProbeViews;
        // 0.10.29: lights 4 - 15 direct (space9)
        ranges[10].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_UAV;
        ranges[10].NumDescriptors = 3;
        ranges[10].RegisterSpace = 9;
        ranges[10].OffsetInDescriptorsFromTableStart = HeapManyLight;
        // 0.10.42: the motion (u0 space10) and the meshes' positions last frame (t0 space10)
        ranges[11].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_UAV;
        ranges[11].NumDescriptors = 1;
        ranges[11].RegisterSpace = 10;
        ranges[11].OffsetInDescriptorsFromTableStart = HeapMotion;
        ranges[12].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV;
        ranges[12].NumDescriptors = MaxMeshSlots;
        ranges[12].RegisterSpace = 10;
        ranges[12].OffsetInDescriptorsFromTableStart = HeapMeshPrevPositions;
        // 0.10.43: the characters' smooth normals (u2 space10)
        ranges[13].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_UAV;
        ranges[13].NumDescriptors = 1;
        ranges[13].BaseShaderRegister = 2;
        ranges[13].RegisterSpace = 10;
        ranges[13].OffsetInDescriptorsFromTableStart = HeapSurfaceNormals;
        // stage 2 (the skin line): the light through thin skin (u1 space10: u0 is the motion's since 0.10.42)
        ranges[14].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_UAV;
        ranges[14].NumDescriptors = 1;
        ranges[14].BaseShaderRegister = 1;
        ranges[14].RegisterSpace = 10;
        ranges[14].OffsetInDescriptorsFromTableStart = HeapSkinTrans;
        // stage 2: the characters' smoothness per pixel (t0 space11: t0 - t1023 space10 are the meshes' last positions)
        ranges[15].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV;
        ranges[15].NumDescriptors = 1;
        ranges[15].RegisterSpace = 11;
        ranges[15].OffsetInDescriptorsFromTableStart = HeapCharacterSmoothness;
        // the liquid line (P1): the wetness atlas (t0 space12) and every geometry record's rectangle in it (t1 space12), the
        // liquid's heap slots HeapLiquid + 2 and + 3 (null views while there is no atlas: reads give 0, dry). Always the table's
        // last range + 1: merged after the skin line (its ranges[15], t0 space11) this is ranges[16]; merged first, the skin
        // line's moves up. A merge changes only the index and NumDescriptorRanges (2026-11-02)
        ranges[16].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV;
        ranges[16].NumDescriptors = 2;
        ranges[16].BaseShaderRegister = 0;
        ranges[16].RegisterSpace = 12;
        ranges[16].OffsetInDescriptorsFromTableStart = HeapLiquid + 2;
        // 2026-11-11: super resolution's motion vectors from the rays' own motion (u3 space10)
        ranges[17].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_UAV;
        ranges[17].NumDescriptors = 1;
        ranges[17].BaseShaderRegister = 3;
        ranges[17].RegisterSpace = 10;
        ranges[17].OffsetInDescriptorsFromTableStart = HeapScreenMotion;
        // 2026-12-13 (the skin line): the traced subsurface scattering: the result and its history x2 (u4 - u6 space10)
        ranges[18].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_UAV;
        ranges[18].NumDescriptors = 3;
        ranges[18].BaseShaderRegister = 4;
        ranges[18].RegisterSpace = 10;
        ranges[18].OffsetInDescriptorsFromTableStart = HeapSkinScatter;
        D3D12_ROOT_PARAMETER parameters[12] = {};
        parameters[0].ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE;
        parameters[0].DescriptorTable.NumDescriptorRanges = 19;
        parameters[0].DescriptorTable.pDescriptorRanges = ranges;
        parameters[0].ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
        parameters[1].ParameterType = D3D12_ROOT_PARAMETER_TYPE_SRV;
        parameters[1].Descriptor.ShaderRegister = 0;
        parameters[1].ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
        parameters[2].ParameterType = D3D12_ROOT_PARAMETER_TYPE_CBV;
        parameters[2].Descriptor.ShaderRegister = 0;
        parameters[2].ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
        parameters[3].ParameterType = D3D12_ROOT_PARAMETER_TYPE_UAV;
        parameters[3].Descriptor.ShaderRegister = 3;
        parameters[3].ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
        parameters[4].ParameterType = D3D12_ROOT_PARAMETER_TYPE_SRV;
        parameters[4].Descriptor.ShaderRegister = 2;
        parameters[4].ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
        // 0.10.15: [5] u28 / [6] u29 the indirect light's reservoirs (root UAVs: structured buffers)
        for (int p = 5; p < 7; p++)
        {
            parameters[p].ParameterType = D3D12_ROOT_PARAMETER_TYPE_UAV;
            parameters[p].Descriptor.ShaderRegister = 28 + (p - 5);
            parameters[p].ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
        }
        // 0.10.18: [7] u30 the clouds' sky and shadow maps (root UAV: a structured buffer)
        parameters[7].ParameterType = D3D12_ROOT_PARAMETER_TYPE_UAV;
        parameters[7].Descriptor.ShaderRegister = 30;
        parameters[7].ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
        // 0.10.21: [8] t3 the emitters listed (root SRV), [9] u31 their power and running sum (root UAV)
        parameters[8].ParameterType = D3D12_ROOT_PARAMETER_TYPE_SRV;
        parameters[8].Descriptor.ShaderRegister = 3;
        parameters[8].ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
        parameters[9].ParameterType = D3D12_ROOT_PARAMETER_TYPE_UAV;
        parameters[9].Descriptor.ShaderRegister = 31;
        parameters[9].ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
        // 0.10.53: [10] u32 / [11] u33 ReSTIR DI's reservoirs (root UAVs: structured buffers)
        for (int p = 10; p < 12; p++)
        {
            parameters[p].ParameterType = D3D12_ROOT_PARAMETER_TYPE_UAV;
            parameters[p].Descriptor.ShaderRegister = 32 + (p - 10);
            parameters[p].ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
        }
        D3D12_STATIC_SAMPLER_DESC sampler = {};
        sampler.Filter = D3D12_FILTER_MIN_MAG_MIP_LINEAR;
        sampler.AddressU = sampler.AddressV = sampler.AddressW = D3D12_TEXTURE_ADDRESS_MODE_WRAP;
        sampler.MaxLOD = D3D12_FLOAT32_MAX;
        sampler.ComparisonFunc = D3D12_COMPARISON_FUNC_NEVER;
        sampler.ShaderRegister = 0;
        sampler.ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
        D3D12_ROOT_SIGNATURE_DESC rootDesc = {};
        rootDesc.NumParameters = 12;
        rootDesc.pParameters = parameters;
        rootDesc.NumStaticSamplers = 1;
        rootDesc.pStaticSamplers = &sampler;
        ComPtr<ID3DBlob> blob, error;
        HRESULT hr = D3D12SerializeRootSignature(&rootDesc, D3D_ROOT_SIGNATURE_VERSION_1, &blob, &error);
        if (FAILED(hr))
        {
            Log("D3D12SerializeRootSignature failed: 0x%08X %s", static_cast<unsigned>(hr),
                error ? static_cast<const char*>(error->GetBufferPointer()) : "");
            return false;
        }
        CHECK(b.dev12->CreateRootSignature(0, blob->GetBufferPointer(), blob->GetBufferSize(), IID_PPV_ARGS(&b.rootSignature)));

        // 0.9.0: GPU skinning (Skin.hlsl): constants, the rest positions, influences, slots and palette (root SRVs), the posed
        // positions (root UAV)
        {
            // 2026-11-11: + the blend shapes (root SRVs 6-8: t4 ranges, t5 entries, t6 weights; constant 5: the shape frames)
            D3D12_ROOT_PARAMETER skinParameters[9] = {};
            skinParameters[0].ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS;
            skinParameters[0].Constants.ShaderRegister = 0;
            skinParameters[0].Constants.Num32BitValues = 5;
            for (UINT i = 1; i <= 4; i++)
            {
                skinParameters[i].ParameterType = D3D12_ROOT_PARAMETER_TYPE_SRV;
                skinParameters[i].Descriptor.ShaderRegister = i - 1;
            }
            skinParameters[5].ParameterType = D3D12_ROOT_PARAMETER_TYPE_UAV;
            skinParameters[5].Descriptor.ShaderRegister = 0;
            for (UINT i = 6; i <= 8; i++)
            {
                skinParameters[i].ParameterType = D3D12_ROOT_PARAMETER_TYPE_SRV;
                skinParameters[i].Descriptor.ShaderRegister = i - 2;
            }
            for (D3D12_ROOT_PARAMETER& parameter : skinParameters)
                parameter.ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
            D3D12_ROOT_SIGNATURE_DESC skinDesc = {};
            skinDesc.NumParameters = 9;
            skinDesc.pParameters = skinParameters;
            ComPtr<ID3DBlob> skinBlob, skinError;
            if (FAILED(D3D12SerializeRootSignature(&skinDesc, D3D_ROOT_SIGNATURE_VERSION_1, &skinBlob, &skinError)))
            {
                Log("skinning root signature failed: %s", skinError ? static_cast<const char*>(skinError->GetBufferPointer()) : "");
                return false;
            }
            CHECK(b.dev12->CreateRootSignature(0, skinBlob->GetBufferPointer(), skinBlob->GetBufferSize(), IID_PPV_ARGS(&b.skinRootSignature)));
            D3D12_COMPUTE_PIPELINE_STATE_DESC skinPipeline = {};
            skinPipeline.pRootSignature = b.skinRootSignature.Get();
            skinPipeline.CS.pShaderBytecode = g_SkinCS;
            skinPipeline.CS.BytecodeLength = sizeof(g_SkinCS);
            CHECK(b.dev12->CreateComputePipelineState(&skinPipeline, IID_PPV_ARGS(&b.skinPipeline)));
        }

        // ray tracing pipeline state object
        const wchar_t* exportNames[35] = {L"RayGen", L"BadgeRayGen", L"ShadowRayGen", L"AORayGen", L"AOTemporalRayGen", L"AOBlurRayGen",
                                          L"AOFilter2RayGen", L"AOFilter4RayGen", L"GIRayGen", L"Miss", L"ShadowMiss", L"ClosestHit", L"BadgeHit",
                                          L"SceneAnyHit", L"ReflectionRayGen", L"ReflTemporalRayGen", L"ReflFilterRayGen", L"ProbeRayGen",
                                          L"ProbeStateRayGen", L"ProbeIrradianceRayGen", L"ProbeDistanceRayGen", L"LightTemporalRayGen",
                                          L"FogRayGen", L"GISpatialRayGen", L"CloudMapRayGen", L"EmitterPowerRayGen", L"EmitterCdfRayGen",
                                          L"FogFilterRayGen", L"ReferenceRayGen", L"ManyLightRayGen", L"ManyFilterRayGen",
                                          L"SkinTransmissionRayGen", L"ManySpatialRayGen", L"ScreenMotionRayGen", L"SkinScatterRayGen"};
        D3D12_EXPORT_DESC exports[35] = {};
        for (int i = 0; i < 35; i++)
            exports[i].Name = exportNames[i];
        D3D12_DXIL_LIBRARY_DESC library = {};
        library.DXILLibrary.pShaderBytecode = g_RtShaders;
        library.DXILLibrary.BytecodeLength = sizeof(g_RtShaders);
        library.NumExports = 35;
        library.pExports = exports;

        // the scene's hit group: its any-hit shader only runs for non-opaque (cut-out) geometry
        D3D12_HIT_GROUP_DESC hitGroup = {};
        hitGroup.HitGroupExport = L"HitGroup";
        hitGroup.Type = D3D12_HIT_GROUP_TYPE_TRIANGLES;
        hitGroup.ClosestHitShaderImport = L"ClosestHit";
        hitGroup.AnyHitShaderImport = L"SceneAnyHit";
        D3D12_HIT_GROUP_DESC badgeGroup = {};
        badgeGroup.HitGroupExport = L"BadgeHitGroup";
        badgeGroup.Type = D3D12_HIT_GROUP_TYPE_TRIANGLES;
        badgeGroup.ClosestHitShaderImport = L"BadgeHit";

        D3D12_RAYTRACING_SHADER_CONFIG shaderConfig = {};
        shaderConfig.MaxPayloadSizeInBytes = 7 * sizeof(float);   // Payload { float T; uint Instance; float2 Bary; uint Record; uint Primitive; uint Normal; }
        shaderConfig.MaxAttributeSizeInBytes = 2 * sizeof(float); // triangle barycentrics

        D3D12_GLOBAL_ROOT_SIGNATURE globalRoot = {};
        globalRoot.pGlobalRootSignature = b.rootSignature.Get();

        // every ray is traced from a ray generation shader
        // 0.9.78: config1: with DXR 1.2 the pipeline allows opacity micromaps (traversal meeting one without it is undefined)
        D3D12_RAYTRACING_PIPELINE_CONFIG1 pipelineConfig = {};
        pipelineConfig.MaxTraceRecursionDepth = 1;
        pipelineConfig.Flags = b.ommSupported ? D3D12_RAYTRACING_PIPELINE_FLAG_ALLOW_OPACITY_MICROMAPS : D3D12_RAYTRACING_PIPELINE_FLAG_NONE;

        D3D12_STATE_SUBOBJECT subobjects[6] = {};
        subobjects[0].Type = D3D12_STATE_SUBOBJECT_TYPE_DXIL_LIBRARY;
        subobjects[0].pDesc = &library;
        subobjects[1].Type = D3D12_STATE_SUBOBJECT_TYPE_HIT_GROUP;
        subobjects[1].pDesc = &hitGroup;
        subobjects[2].Type = D3D12_STATE_SUBOBJECT_TYPE_HIT_GROUP;
        subobjects[2].pDesc = &badgeGroup;
        subobjects[3].Type = D3D12_STATE_SUBOBJECT_TYPE_RAYTRACING_SHADER_CONFIG;
        subobjects[3].pDesc = &shaderConfig;
        subobjects[4].Type = D3D12_STATE_SUBOBJECT_TYPE_GLOBAL_ROOT_SIGNATURE;
        subobjects[4].pDesc = &globalRoot;
        subobjects[5].Type = D3D12_STATE_SUBOBJECT_TYPE_RAYTRACING_PIPELINE_CONFIG1;
        subobjects[5].pDesc = &pipelineConfig;
        D3D12_STATE_OBJECT_DESC pipelineDesc = {};
        pipelineDesc.Type = D3D12_STATE_OBJECT_TYPE_RAYTRACING_PIPELINE;
        pipelineDesc.NumSubobjects = 6;
        pipelineDesc.pSubobjects = subobjects;
        CHECK(b.dev12->CreateStateObject(&pipelineDesc, IID_PPV_ARGS(&b.pipeline)));

        // shader table, each table 64-byte aligned: ray generation (preview, badge, shadow, occlusion, occlusion history,
        // filter passes 1 - 3, 0.8.4 the indirect light) at 0 - 8 x 64, misses (primary, shadow) at 9 x 64, hit groups
        // (scene, badge: an instance's hit-group contribution picks one) at 10 x 64
        ComPtr<ID3D12StateObjectProperties> properties;
        CHECK(b.pipeline.As(&properties));
        // 0.9.1: + the reflections' three ray generation shaders at 9 - 11 x 64; 0.9.2: the probes' four at 12 - 15 x 64;
        // misses at 16 x 64, hit groups at 17 x 64
        // 0.9.67: + the lights' visibility history at 16 x 64; misses at 17 x 64, hit groups at 18 x 64
        // 0.10.13: + the air's light at 17 x 64; misses at 18 x 64, hit groups at 19 x 64
        // 0.10.15: + the indirect light's spatial reuse (ReSTIR GI) at 18 x 64; misses at 19 x 64, hit groups at 20 x 64
        // 0.10.18: + the clouds' maps at 19 x 64; misses at 20 x 64, hit groups at 21 x 64
        // 0.10.21: + the emitters' power and running sum at 20 and 21 x 64; misses at 22 x 64, hit groups at 23 x 64
        // 0.10.26: + the air's light filter at 22 x 64; misses at 23 x 64, hit groups at 24 x 64
        // 0.10.28: + the reference path tracer at 23 x 64; misses at 24 x 64, hit groups at 25 x 64
        // 0.10.29: + lights 4 - 15 direct and its filter at 24, 25 x 64; misses at 26 x 64, hit groups at 27 x 64
        // stage 2 (the skin line): + the light through thin skin at 26 x 64; misses at 27 x 64, hit groups at 28 x 64
        // 0.10.53: + ReSTIR DI's spatial reuse at 27 x 64; misses at 28 x 64, hit groups at 29 x 64
        // 2026-11-11: + super resolution's motion vectors at 28 x 64; misses at 29 x 64, hit groups at 30 x 64
        const wchar_t* names[34] = {L"RayGen", L"BadgeRayGen", L"ShadowRayGen", L"AORayGen", L"AOTemporalRayGen", L"AOBlurRayGen",
                                    L"AOFilter2RayGen", L"AOFilter4RayGen", L"GIRayGen", L"ReflectionRayGen", L"ReflTemporalRayGen", L"ReflFilterRayGen",
                                    L"ProbeRayGen", L"ProbeStateRayGen", L"ProbeIrradianceRayGen", L"ProbeDistanceRayGen", L"LightTemporalRayGen",
                                    L"FogRayGen", L"GISpatialRayGen", L"CloudMapRayGen", L"EmitterPowerRayGen", L"EmitterCdfRayGen",
                                    L"FogFilterRayGen", L"ReferenceRayGen", L"ManyLightRayGen", L"ManyFilterRayGen",
                                    L"SkinTransmissionRayGen", L"ManySpatialRayGen", L"ScreenMotionRayGen", L"SkinScatterRayGen", L"Miss", L"ShadowMiss",
                                    L"HitGroup",
                                    L"BadgeHitGroup"};
        const UINT64 offsets[34] = {0, TableAlignment, 2 * TableAlignment, 3 * TableAlignment, 4 * TableAlignment, 5 * TableAlignment,
                                    6 * TableAlignment, 7 * TableAlignment, 8 * TableAlignment, 9 * TableAlignment, 10 * TableAlignment,
                                    11 * TableAlignment, 12 * TableAlignment, 13 * TableAlignment, 14 * TableAlignment, 15 * TableAlignment,
                                    16 * TableAlignment, 17 * TableAlignment, 18 * TableAlignment, 19 * TableAlignment, 20 * TableAlignment,
                                    21 * TableAlignment, 22 * TableAlignment, 23 * TableAlignment, 24 * TableAlignment,
                                    25 * TableAlignment, 26 * TableAlignment, 27 * TableAlignment, 28 * TableAlignment, 29 * TableAlignment,
                                    30 * TableAlignment, 30 * TableAlignment + RecordSize, 31 * TableAlignment,
                                    31 * TableAlignment + RecordSize}; // 2026-12-13: SkinScatterRayGen at 29, the miss and hit tables one on
        unsigned char table[32 * TableAlignment] = {};
        for (int i = 0; i < 34; i++)
        {
            const void* id = properties->GetShaderIdentifier(names[i]);
            if (!id)
            {
                Log("shader identifier missing: %ls", names[i]);
                return false;
            }
            memcpy(table + offsets[i], id, RecordSize);
        }
        if (!CreateUploadBuffer(b.dev12.Get(), sizeof(table), b.shaderTable) || !WriteUpload(b.shaderTable.Get(), table, sizeof(table)))
            return false;
        D3D12_GPU_VIRTUAL_ADDRESS base = b.shaderTable->GetGPUVirtualAddress();
        b.rayGenRecord = base;
        b.badgeRayGenRecord = base + TableAlignment;
        b.shadowRayGenRecord = base + 2 * TableAlignment;
        b.aoRayGenRecord = base + 3 * TableAlignment;
        b.aoTemporalRayGenRecord = base + 4 * TableAlignment;
        b.aoBlurRayGenRecord = base + 5 * TableAlignment;
        b.aoFilter2RayGenRecord = base + 6 * TableAlignment;
        b.aoFilter4RayGenRecord = base + 7 * TableAlignment;
        b.giRayGenRecord = base + 8 * TableAlignment;
        b.reflRayGenRecord = base + 9 * TableAlignment;
        b.reflTemporalRayGenRecord = base + 10 * TableAlignment;
        b.reflFilterRayGenRecord = base + 11 * TableAlignment;
        b.probeRayGenRecord = base + 12 * TableAlignment;
        b.probeStateRayGenRecord = base + 13 * TableAlignment;
        b.probeIrradianceRayGenRecord = base + 14 * TableAlignment;
        b.probeDistanceRayGenRecord = base + 15 * TableAlignment;
        b.lightTemporalRayGenRecord = base + 16 * TableAlignment;
        b.fogRayGenRecord = base + 17 * TableAlignment;
        b.giSpatialRayGenRecord = base + 18 * TableAlignment;
        b.cloudMapRayGenRecord = base + 19 * TableAlignment;
        b.emitterPowerRayGenRecord = base + 20 * TableAlignment;
        b.emitterCdfRayGenRecord = base + 21 * TableAlignment;
        b.fogFilterRayGenRecord = base + 22 * TableAlignment;
        b.referenceRayGenRecord = base + 23 * TableAlignment;
        b.manyLightRayGenRecord = base + 24 * TableAlignment;
        b.manyFilterRayGenRecord = base + 25 * TableAlignment;
        b.skinTransRayGenRecord = base + 26 * TableAlignment; // stage 2 (the skin line)
        b.manySpatialRayGenRecord = base + 27 * TableAlignment; // 0.10.53
        b.screenMotionRayGenRecord = base + 28 * TableAlignment; // 2026-11-11
        b.skinScatterRayGenRecord = base + 29 * TableAlignment; // 2026-12-13 (the skin line)
        b.missTable = base + 30 * TableAlignment;
        b.hitTable = base + 31 * TableAlignment;
        return true;
    }

    D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS BottomInputs(D3D12_RAYTRACING_GEOMETRY_DESC& geometry, D3D12_GPU_VIRTUAL_ADDRESS vertices,
                                                                     UINT vertexCount, D3D12_GPU_VIRTUAL_ADDRESS indices, UINT indexCount,
                                                                     D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAGS flags)
    {
        geometry = {};
        geometry.Type = D3D12_RAYTRACING_GEOMETRY_TYPE_TRIANGLES;
        geometry.Flags = D3D12_RAYTRACING_GEOMETRY_FLAG_OPAQUE;
        geometry.Triangles.VertexBuffer.StartAddress = vertices;
        geometry.Triangles.VertexBuffer.StrideInBytes = 3 * sizeof(float);
        geometry.Triangles.VertexFormat = DXGI_FORMAT_R32G32B32_FLOAT;
        geometry.Triangles.VertexCount = vertexCount;
        geometry.Triangles.IndexBuffer = indices;
        geometry.Triangles.IndexCount = indices ? indexCount : 0;
        geometry.Triangles.IndexFormat = indices ? DXGI_FORMAT_R32_UINT : DXGI_FORMAT_UNKNOWN;
        D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS inputs = {};
        inputs.Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL;
        inputs.Flags = flags;
        inputs.NumDescs = 1;
        inputs.DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY;
        inputs.pGeometryDescs = &geometry;
        return inputs;
    }

    // a static bottom-level structure built once at init (test triangle, badge pyramid)
    bool CreateStaticBlas(Bridge& b, const float* vertices, UINT vertexCount, const uint32_t* indices, UINT indexCount,
                          ComPtr<ID3D12Resource>& vertexBuffer, ComPtr<ID3D12Resource>& indexBuffer, ComPtr<ID3D12Resource>& blas,
                          ComPtr<ID3D12Resource>& scratch, D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC& build,
                          D3D12_RAYTRACING_GEOMETRY_DESC& geometry)
    {
        const size_t vertexBytes = static_cast<size_t>(vertexCount) * 3 * sizeof(float);
        if (!CreateUploadBuffer(b.dev12.Get(), vertexBytes, vertexBuffer) || !WriteUpload(vertexBuffer.Get(), vertices, vertexBytes))
            return false;
        if (indices)
        {
            const size_t indexBytes = static_cast<size_t>(indexCount) * sizeof(uint32_t);
            if (!CreateUploadBuffer(b.dev12.Get(), indexBytes, indexBuffer) || !WriteUpload(indexBuffer.Get(), indices, indexBytes))
                return false;
        }
        D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS inputs =
            BottomInputs(geometry, vertexBuffer->GetGPUVirtualAddress(), vertexCount, indices ? indexBuffer->GetGPUVirtualAddress() : 0, indexCount,
                         D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE);
        D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO info = {};
        b.dev12->GetRaytracingAccelerationStructurePrebuildInfo(&inputs, &info);
        if (info.ResultDataMaxSizeInBytes == 0)
        {
            Log("static geometry prebuild info is empty");
            return false;
        }
        if (!CreateUavBuffer(b.dev12.Get(), Align(info.ResultDataMaxSizeInBytes, AsAlignment), D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE, blas) ||
            !CreateUavBuffer(b.dev12.Get(), Align(std::max<UINT64>(info.ScratchDataSizeInBytes, 1), AsAlignment), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, scratch))
            return false;
        build = {};
        build.DestAccelerationStructureData = blas->GetGPUVirtualAddress();
        build.Inputs = inputs;
        build.ScratchAccelerationStructureData = scratch->GetGPUVirtualAddress();
        return true;
    }

    bool CreateStatic(Bridge& b)
    {
        // milestone 1 test triangle
        const float triangle[9] = {0.0f, 0.8f, 0.0f, 0.7f, -0.5f, 0.0f, -0.7f, -0.5f, 0.0f};
        D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC triangleBuild;
        D3D12_RAYTRACING_GEOMETRY_DESC triangleGeometry;
        ComPtr<ID3D12Resource> noIndices;
        if (!CreateStaticBlas(b, triangle, 3, nullptr, 0, b.testVertices, noIndices, b.testBlas, b.testBlasScratch, triangleBuild, triangleGeometry))
            return false;
        triangleBuild.Inputs.pGeometryDescs = &triangleGeometry;

        // the badge pyramid: a regular tetrahedron in a sphere of PyramidRadius, apex up, base corners at 90 / 210 / 330
        // degrees. Primitive order matters, BadgeHit looks the face normals up by PrimitiveIndex(): the base, then the
        // face opposite each base corner
        float pyramid[12] = {0.0f, PyramidRadius, 0.0f};
        for (int corner = 0; corner < 3; corner++)
        {
            const float angle = (90.0f + 120.0f * static_cast<float>(corner)) * 3.14159265f / 180.0f;
            const float ring = 0.94280904f * PyramidRadius;
            pyramid[3 + corner * 3 + 0] = ring * std::cos(angle);
            pyramid[3 + corner * 3 + 1] = -PyramidRadius / 3.0f;
            pyramid[3 + corner * 3 + 2] = ring * std::sin(angle);
        }
        const uint32_t pyramidIndices[12] = {1, 3, 2, 0, 2, 3, 0, 3, 1, 0, 1, 2};
        D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC pyramidBuild;
        D3D12_RAYTRACING_GEOMETRY_DESC pyramidGeometry;
        if (!CreateStaticBlas(b, pyramid, 4, pyramidIndices, 12, b.pyramidVertices, b.pyramidIndices, b.pyramidBlas, b.pyramidBlasScratch,
                              pyramidBuild, pyramidGeometry))
            return false;
        pyramidBuild.Inputs.pGeometryDescs = &pyramidGeometry;

        // per slot constants (one 256-byte block each)
        D3D12_RANGE noRead = {0, 0};
        for (UINT i = 0; i < FrameSlots; i++)
        {
            if (!CreateUploadBuffer(b.dev12.Get(), ConstantsSize, b.constants[i]))
                return false;
            CHECK(b.constants[i]->Map(0, &noRead, reinterpret_cast<void**>(&b.constantsData[i])));
        }

        // orientation counters: a raw UAV buffer, zeroed each frame from an upload buffer, copied to a readback per slot
        const UINT64 counterBytes = CounterCount * sizeof(uint32_t);
        const uint32_t zeros[CounterCount] = {};
        // 0.10.18: the clouds' maps
        if (!CreateUavBuffer(b.dev12.Get(), static_cast<UINT64>(CloudMapTexels) * 16u, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, b.cloudMaps12))
            return false;
        // 0.10.21: the emitters listed (mapped for good) and their power
        if (!CreateUavBuffer(b.dev12.Get(), static_cast<UINT64>(MaxEmitters * 2 + 4) * 4u, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, b.emitterPower12))
            return false;
        for (UINT s = 0; s < FrameSlots; s++)
        {
            if (!CreateUploadBuffer(b.dev12.Get(), static_cast<UINT64>(MaxEmitters) * sizeof(EmitterRangeCpu), b.emitters[s]))
                return false;
            D3D12_RANGE emitterNoRead = {0, 0};
            CHECK(b.emitters[s]->Map(0, &emitterNoRead, reinterpret_cast<void**>(&b.emitterData[s])));
        }
        if (!CreateUavBuffer(b.dev12.Get(), counterBytes, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, b.counters) ||
            !CreateUploadBuffer(b.dev12.Get(), counterBytes, b.countersZero) || !WriteUpload(b.countersZero.Get(), zeros, sizeof(zeros)) ||
            !CreateBuffer(b.dev12.Get(), counterBytes * FrameSlots, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_FLAG_NONE,
                          D3D12_RESOURCE_STATE_COPY_DEST, b.countersReadback))
            return false;
        void* counters = nullptr;
        CHECK(b.countersReadback->Map(0, nullptr, &counters));
        b.countersData = static_cast<const uint32_t*>(counters);

        // GPU timing: three timestamps per slot, resolved into a persistently mapped readback buffer
        D3D12_QUERY_HEAP_DESC queryDesc = {};
        queryDesc.Type = D3D12_QUERY_HEAP_TYPE_TIMESTAMP;
        queryDesc.Count = TimestampsPerSlot * FrameSlots;
        CHECK(b.dev12->CreateQueryHeap(&queryDesc, IID_PPV_ARGS(&b.timestamps)));
        if (!CreateBuffer(b.dev12.Get(), TimestampsPerSlot * FrameSlots * sizeof(UINT64), D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_FLAG_NONE,
                          D3D12_RESOURCE_STATE_COPY_DEST, b.timestampReadback))
            return false;
        void* readback = nullptr;
        CHECK(b.timestampReadback->Map(0, nullptr, &readback));
        b.timestampData = static_cast<const UINT64*>(readback);
        CHECK(b.queue->GetTimestampFrequency(&b.timestampFrequency));

        // build both now and wait for them
        CHECK(b.allocators[0]->Reset());
        CHECK(b.list->Reset(b.allocators[0].Get(), nullptr));
        b.list->BuildRaytracingAccelerationStructure(&triangleBuild, 0, nullptr);
        b.list->BuildRaytracingAccelerationStructure(&pyramidBuild, 0, nullptr);
        D3D12_RESOURCE_BARRIER barrier = GlobalUavBarrier();
        b.list->ResourceBarrier(1, &barrier);
        CHECK(b.list->Close());
        ID3D12CommandList* lists[] = {b.list.Get()};
        b.queue->ExecuteCommandLists(1, lists);
        const UINT64 built = ++b.fenceValue;
        CHECK(b.queue->Signal(b.fence12.Get(), built));
        return WaitForFence(b, built);
    }

    // 2026-11-12 (the first start's shader compile shown by the badge, the game not frozen meanwhile): Init runs on a
    // thread of its own (StartInit); the render thread and the game go on, the bridge is used once the state says ready. The
    // step under way for RTB_GetInitProgress: 1 Streamline, 2 devices, 3 shared objects, 4 ray tracing pipeline, 5 static
    // resources, 6 DLSS on the device, 7 liquid kernels; 0 not starting
    std::atomic<int> g_initStep{0};
    std::atomic<double> g_initStartedMs{0.0}, g_initStepStartedMs{0.0};
    std::atomic<bool> g_initCancel{false}; // EventShutdown during the start: stop after the step under way
    HANDLE g_initThread = nullptr;         // render thread only

    bool Init()
    {
        LARGE_INTEGER frequency = {}, start = {}, end = {};
        QueryPerformanceFrequency(&frequency);
        QueryPerformanceCounter(&start);
        auto b = std::make_unique<Bridge>();
        b->width = static_cast<UINT>(g_requestedWidth.load());
        b->height = static_cast<UINT>(g_requestedHeight.load());
        std::string adapter;
        D3D12_RAYTRACING_TIER tier = D3D12_RAYTRACING_TIER_NOT_SUPPORTED;
        // 2026-11-12 (a live test: every scene change froze the game for about 8 s, init 3.7 s on the render thread;
        // 0.2 s when this restart per scene was made): the time of each step, logged with "ready"
        double steps[7] = {};
        LARGE_INTEGER mark = start;
        g_initStartedMs = NowMs();
        g_initStepStartedMs = g_initStartedMs.load();
        g_initStep = 1;
        auto step = [&](int i) {
            LARGE_INTEGER now = {};
            QueryPerformanceCounter(&now);
            steps[i] = static_cast<double>(now.QuadPart - mark.QuadPart) * 1000.0 / static_cast<double>(frequency.QuadPart);
            mark = now;
            g_initStepStartedMs = NowMs();
            g_initStep = i + 2;
            return !g_initCancel.load();
        };
        DlssPreInit(); // 2026-11-11: Streamline before our D3D12 device (when its DLLs are beside the bridge)
        bool created = step(0);
        created = created && CreateDevices(*b, adapter, tier);
        created = step(1) && created;
        created = created && CreateSharedObjects(*b);
        created = step(2) && created;
        created = created && CreatePipeline(*b);
        created = step(3) && created;
        created = created && CreateStatic(*b);
        created = step(4) && created;
        if (g_initCancel.load())
        {
            Log("start cancelled (the bridge was shut down meanwhile)");
            if (b->fence12 && b->fenceValue != 0)
                ReleaseWaiters(*b);
            return false;
        }
        if (!created)
        {
            SetInfo("init failed on " + (adapter.empty() ? std::string("?") : adapter) + " (see log)");
            if (b->fence12 && b->fenceValue != 0)
                ReleaseWaiters(*b);
            return false;
        }
        char info[512];
        snprintf(info, sizeof(info), "%s | DXR tier %d.%d | output %ux%u", adapter.c_str(), static_cast<int>(tier) / 10,
                 static_cast<int>(tier) % 10, b->width, b->height);
        SetInfo(info);
        DlssDeviceReady(*b); // 2026-11-11: Streamline told of our device, DLSS asked for on its adapter
        step(5);
        QueryPerformanceCounter(&end);
        Log("ready: %s (init %.0f ms, on its own thread)", info,
            static_cast<double>(end.QuadPart - start.QuadPart) * 1000.0 / static_cast<double>(frequency.QuadPart));
        // the liquid line: failing only leaves the liquid off
        {
            liquid::HeapLayout layout;
            layout.meshIndices = HeapMeshIndices;
            layout.meshUVs = HeapMeshUVs;
            layout.meshUV1s = HeapMeshUV1s;
            layout.meshPositions = HeapMeshPositions;
            layout.meshPrevPositions = HeapMeshPrevPositions;
            layout.depth = HeapDepth;
            layout.liquid = HeapLiquid;
            liquid::Create(b->dev12.Get(), b->dev11.Get(), b->queue.Get(), b->heap.Get(), b->descriptorSize, layout, &Log);
        }
        step(6);
        Log("init steps (ms): Streamline %.0f, devices %.0f, shared objects %.0f, ray tracing pipeline %.0f, static resources %.0f, "
            "DLSS on the device %.0f, liquid %.0f", steps[0], steps[1], steps[2], steps[3], steps[4], steps[5], steps[6]);
        g_width = static_cast<int>(b->width);
        g_height = static_cast<int>(b->height);
        g_outputSrv = b->outputSrv.Get();
        g_badgeSrv = b->badgeSrv.Get();
        {
            // 2026-11-13: the list of what entered the top level is this device's. It outlived a device before, and the
            // post-mortem of the live test's first hang then showed meshes from the old device beside the new one's (their
            // frame numbers 2443 against 3), which reads as a top level holding two scenes at once and is not what happened
            std::lock_guard<std::mutex> lock(g_enteredMutex);
            g_entered.clear();
        }
        // the dispatch orders kept for a post-mortem are the old device's too (set before g_bridge, so no frame records now)
        g_passOrder.clear();
        for (std::vector<const char*>& order : g_passOrderHistory)
            order.clear();
        g_passOrderNewest = -1;
        ForgetFrameNotes(); // 2026-12-12
        g_bridge = std::move(b);
        return true;
    }

    // ---- per frame

    void WriteTransform(D3D12_RAYTRACING_INSTANCE_DESC& instance, const float* m)
    {
        for (int row = 0; row < 3; row++)
            for (int column = 0; column < 4; column++)
                instance.Transform[row][column] = m[row * 4 + column];
    }

    // ---- see-through parts (0.3.3)

    // a view format for Unity's typeless textures (render textures, sRGB-capable textures)
    DXGI_FORMAT TypedFormat(DXGI_FORMAT format)
    {
        switch (format)
        {
        case DXGI_FORMAT_R8G8B8A8_TYPELESS: return DXGI_FORMAT_R8G8B8A8_UNORM;
        case DXGI_FORMAT_B8G8R8A8_TYPELESS: return DXGI_FORMAT_B8G8R8A8_UNORM;
        case DXGI_FORMAT_B8G8R8X8_TYPELESS: return DXGI_FORMAT_B8G8R8X8_UNORM;
        case DXGI_FORMAT_R10G10B10A2_TYPELESS: return DXGI_FORMAT_R10G10B10A2_UNORM;
        case DXGI_FORMAT_R16G16B16A16_TYPELESS: return DXGI_FORMAT_R16G16B16A16_FLOAT;
        case DXGI_FORMAT_R32G32B32A32_TYPELESS: return DXGI_FORMAT_R32G32B32A32_FLOAT;
        case DXGI_FORMAT_R8_TYPELESS: return DXGI_FORMAT_R8_UNORM;
        case DXGI_FORMAT_R8G8_TYPELESS: return DXGI_FORMAT_R8G8_UNORM;
        case DXGI_FORMAT_BC1_TYPELESS: return DXGI_FORMAT_BC1_UNORM;
        case DXGI_FORMAT_BC2_TYPELESS: return DXGI_FORMAT_BC2_UNORM;
        case DXGI_FORMAT_BC3_TYPELESS: return DXGI_FORMAT_BC3_UNORM;
        case DXGI_FORMAT_BC7_TYPELESS: return DXGI_FORMAT_BC7_UNORM;
        default: return format;
        }
    }

    // Copies the alpha of a Unity texture (any 2D format, mipmapped or not) into a new R8 texture of at most
    // AlphaTextureMaxSize, shared with D3D12: one D3D11 draw, with Unity's context state swapped out and back. Same UV
    // mapping as the source (row 0 = v 0 in both), so the mesh's own UVs address it.
    bool ExtractAlpha(Bridge& b, const SceneMaterial& material, AlphaTexture& out)
    {
        ID3D11Resource* source = material.texture.Get();
        ComPtr<ID3D11Texture2D> texture;
        if (FAILED(source->QueryInterface(IID_PPV_ARGS(&texture))))
            return false;
        D3D11_TEXTURE2D_DESC desc = {};
        texture->GetDesc(&desc);
        if (desc.ArraySize != 1 || desc.SampleDesc.Count != 1 || (desc.BindFlags & D3D11_BIND_SHADER_RESOURCE) == 0 || desc.Width == 0 ||
            desc.Height == 0)
            return false;
        D3D11_SHADER_RESOURCE_VIEW_DESC view = {};
        view.Format = TypedFormat(desc.Format);
        view.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
        view.Texture2D.MipLevels = static_cast<UINT>(-1);
        ComPtr<ID3D11ShaderResourceView> sourceView;
        if (FAILED(b.dev11->CreateShaderResourceView(texture.Get(), &view, &sourceView)))
            return false;
        const UINT longest = std::max(desc.Width, desc.Height);
        const double scale = longest > AlphaTextureMaxSize ? static_cast<double>(AlphaTextureMaxSize) / static_cast<double>(longest) : 1.0;
        const UINT width = std::max<UINT>(1, static_cast<UINT>(static_cast<double>(desc.Width) * scale + 0.5));
        const UINT height = std::max<UINT>(1, static_cast<UINT>(static_cast<double>(desc.Height) * scale + 0.5));
        if (!CreateSharedTexture(b, width, height, DXGI_FORMAT_R8_UNORM, D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE, out.texture11,
                                 out.texture12, nullptr))
            return false;
        ComPtr<ID3D11RenderTargetView> target;
        if (FAILED(b.dev11->CreateRenderTargetView(out.texture11.Get(), nullptr, &target)))
            return false;

        ComPtr<ID3DDeviceContextState> unityState;
        b.ctx11v1->SwapDeviceContextState(b.compositeState.Get(), &unityState);
        const float alphaParams[8] = {1.0f / static_cast<float>(width), 1.0f / static_cast<float>(height), static_cast<float>(material.alphaSource), 0.0f,
                                      material.params[0], material.params[1], 0.0f, 0.0f};
        b.ctx11->UpdateSubresource(b.alphaConstants.Get(), 0, nullptr, alphaParams, 0, 0);
        ID3D11RenderTargetView* targets[] = {target.Get()};
        b.ctx11->OMSetRenderTargets(1, targets, nullptr);
        D3D11_VIEWPORT viewport = {0.0f, 0.0f, static_cast<float>(width), static_cast<float>(height), 0.0f, 1.0f};
        b.ctx11->RSSetViewports(1, &viewport);
        b.ctx11->RSSetState(b.raster.Get());
        b.ctx11->OMSetDepthStencilState(b.noDepth.Get(), 0);
        b.ctx11->OMSetBlendState(b.blendReplace.Get(), nullptr, 0xFFFFFFFFu);
        b.ctx11->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        b.ctx11->IASetInputLayout(nullptr);
        b.ctx11->VSSetShader(b.compositeVs.Get(), nullptr, 0);
        b.ctx11->PSSetShader(b.alphaPs.Get(), nullptr, 0);
        ID3D11ShaderResourceView* views[] = {sourceView.Get()};
        b.ctx11->PSSetShaderResources(0, 1, views);
        ID3D11SamplerState* samplers[] = {b.linearSampler.Get()};
        b.ctx11->PSSetSamplers(0, 1, samplers);
        ID3D11Buffer* buffers[] = {b.alphaConstants.Get()};
        b.ctx11->PSSetConstantBuffers(0, 1, buffers);
        b.ctx11->Draw(3, 0);
        ID3D11ShaderResourceView* noViews[] = {nullptr};
        b.ctx11->PSSetShaderResources(0, 1, noViews);
        ID3D11RenderTargetView* noTargets[] = {nullptr};
        b.ctx11->OMSetRenderTargets(1, noTargets, nullptr);
        b.ctx11v1->SwapDeviceContextState(unityState.Get(), nullptr);
        return true;
    }

    // 0.6.6: the typed (sRGB where it can be) view format of a colour texture: albedo is stored sRGB, the rays want it linear
    DXGI_FORMAT ColorViewFormat(DXGI_FORMAT format)
    {
        switch (format)
        {
        case DXGI_FORMAT_R8G8B8A8_TYPELESS: return DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
        case DXGI_FORMAT_B8G8R8A8_TYPELESS: return DXGI_FORMAT_B8G8R8A8_UNORM_SRGB;
        case DXGI_FORMAT_B8G8R8X8_TYPELESS: return DXGI_FORMAT_B8G8R8X8_UNORM_SRGB;
        case DXGI_FORMAT_BC1_TYPELESS: return DXGI_FORMAT_BC1_UNORM_SRGB;
        case DXGI_FORMAT_BC2_TYPELESS: return DXGI_FORMAT_BC2_UNORM_SRGB;
        case DXGI_FORMAT_BC3_TYPELESS: return DXGI_FORMAT_BC3_UNORM_SRGB;
        case DXGI_FORMAT_BC7_TYPELESS: return DXGI_FORMAT_BC7_UNORM_SRGB;
        default: return TypedFormat(format);
        }
    }

    // 0.6.6: a Unity texture drawn into a new shared texture (Copy.hlsl): mode 0 colour (into sRGB RGBA8, so the rays
    // read linear values), 1 a lightmap as stored, 2 an RGBM lightmap decoded (both into RGBA16F). 0.8.6: mode 3 a
    // character's colour: the source times the blend of colorParams' three colours by mask's r, g, b (into sRGB RGBA8)
    bool CopyTexture(Bridge& b, ID3D11Resource* source, int mode, const float decode[2], AlphaTexture& out, ID3D11Resource* mask = nullptr,
                     const float* colorParams = nullptr)
    {
        const bool colour = mode == 0 || mode == 3;
        ComPtr<ID3D11Texture2D> texture;
        if (!source || FAILED(source->QueryInterface(IID_PPV_ARGS(&texture))))
            return false;
        D3D11_TEXTURE2D_DESC desc = {};
        texture->GetDesc(&desc);
        if (desc.ArraySize != 1 || desc.SampleDesc.Count != 1 || (desc.BindFlags & D3D11_BIND_SHADER_RESOURCE) == 0 || desc.Width == 0 ||
            desc.Height == 0)
            return false;
        D3D11_SHADER_RESOURCE_VIEW_DESC view = {};
        view.Format = colour ? ColorViewFormat(desc.Format) : TypedFormat(desc.Format);
        view.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
        view.Texture2D.MipLevels = static_cast<UINT>(-1);
        ComPtr<ID3D11ShaderResourceView> sourceView;
        if (FAILED(b.dev11->CreateShaderResourceView(texture.Get(), &view, &sourceView)))
            return false;
        const UINT maxSize = colour ? ColorTextureMaxSize : LightmapMaxSize;
        const UINT longest = std::max(desc.Width, desc.Height);
        const double scale = longest > maxSize ? static_cast<double>(maxSize) / static_cast<double>(longest) : 1.0;
        const UINT width = std::max<UINT>(1, static_cast<UINT>(static_cast<double>(desc.Width) * scale + 0.5));
        const UINT height = std::max<UINT>(1, static_cast<UINT>(static_cast<double>(desc.Height) * scale + 0.5));
        const DXGI_FORMAT format = colour ? DXGI_FORMAT_R8G8B8A8_UNORM_SRGB : DXGI_FORMAT_R16G16B16A16_FLOAT;
        if (!CreateSharedTexture(b, width, height, format, D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE, out.texture11, out.texture12, nullptr))
            return false;
        ComPtr<ID3D11RenderTargetView> target;
        if (FAILED(b.dev11->CreateRenderTargetView(out.texture11.Get(), nullptr, &target)))
            return false;
        ComPtr<ID3DDeviceContextState> unityState;
        b.ctx11v1->SwapDeviceContextState(b.compositeState.Get(), &unityState);
        // 0.8.6: the colour mask (raw values, as the game samples it); none or unusable: white (a null view reads 0)
        ComPtr<ID3D11ShaderResourceView> maskView;
        ComPtr<ID3D11Texture2D> maskTexture;
        if (mode == 3 && mask && SUCCEEDED(mask->QueryInterface(IID_PPV_ARGS(&maskTexture))))
        {
            D3D11_TEXTURE2D_DESC maskDesc = {};
            maskTexture->GetDesc(&maskDesc);
            if (maskDesc.ArraySize == 1 && maskDesc.SampleDesc.Count == 1 && (maskDesc.BindFlags & D3D11_BIND_SHADER_RESOURCE) != 0)
            {
                D3D11_SHADER_RESOURCE_VIEW_DESC maskViewDesc = {};
                maskViewDesc.Format = TypedFormat(maskDesc.Format);
                maskViewDesc.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
                maskViewDesc.Texture2D.MipLevels = static_cast<UINT>(-1);
                if (FAILED(b.dev11->CreateShaderResourceView(maskTexture.Get(), &maskViewDesc, &maskView)))
                    maskView.Reset();
            }
        }
        float params[28] = {1.0f / static_cast<float>(width), 1.0f / static_cast<float>(height), static_cast<float>(mode), 0.0f,
                            decode ? decode[0] : 1.0f, decode ? decode[1] : 1.0f, 0.0f, 0.0f};
        if (mode == 3 && colorParams)
            memcpy(params + 8, colorParams, 20 * sizeof(float));
        b.ctx11->UpdateSubresource(b.copyConstants.Get(), 0, nullptr, params, 0, 0);
        ID3D11RenderTargetView* targets[] = {target.Get()};
        b.ctx11->OMSetRenderTargets(1, targets, nullptr);
        D3D11_VIEWPORT viewport = {0.0f, 0.0f, static_cast<float>(width), static_cast<float>(height), 0.0f, 1.0f};
        b.ctx11->RSSetViewports(1, &viewport);
        b.ctx11->RSSetState(b.raster.Get());
        b.ctx11->OMSetDepthStencilState(b.noDepth.Get(), 0);
        b.ctx11->OMSetBlendState(b.blendReplace.Get(), nullptr, 0xFFFFFFFFu);
        b.ctx11->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        b.ctx11->IASetInputLayout(nullptr);
        b.ctx11->VSSetShader(b.compositeVs.Get(), nullptr, 0);
        b.ctx11->PSSetShader(b.copyPs.Get(), nullptr, 0);
        ID3D11ShaderResourceView* views[] = {sourceView.Get(), maskView.Get()};
        b.ctx11->PSSetShaderResources(0, 2, views);
        ID3D11SamplerState* samplers[] = {b.linearSampler.Get()};
        b.ctx11->PSSetSamplers(0, 1, samplers);
        ID3D11Buffer* buffers[] = {b.copyConstants.Get()};
        b.ctx11->PSSetConstantBuffers(0, 1, buffers);
        b.ctx11->Draw(3, 0);
        ID3D11ShaderResourceView* noViews[] = {nullptr, nullptr};
        b.ctx11->PSSetShaderResources(0, 2, noViews);
        ID3D11RenderTargetView* noTargets[] = {nullptr};
        b.ctx11->OMSetRenderTargets(1, noTargets, nullptr);
        b.ctx11v1->SwapDeviceContextState(unityState.Get(), nullptr);
        return true;
    }

    // one copy per key, in a texture slot; failures are remembered (that surface just shows no colour / no lightmap).
    // 0.10.71: a new copy only within the frame's budget for new work (none given: always); otherwise nullptr this frame
    AlphaTexture* EnsureCopy(Bridge& b, std::unordered_map<uint64_t, AlphaTexture>& copies, uint64_t key, ID3D11Resource* source, int mode,
                             const float decode[2], ID3D11Resource* mask = nullptr, const float* colorParams = nullptr,
                             NewWorkBudget* budget = nullptr)
    {
        auto it = copies.find(key);
        if (it == copies.end())
        {
            if (budget && !budget->Allow())
            {
                budget->deferredCopies++;
                return nullptr;
            }
            const double started = NowMs();
            AlphaTexture copy;
            const UINT slot = TakeSlot(b.freeTextureSlots);
            if (slot != NoSlot && CopyTexture(b, source, mode, decode, copy, mask, colorParams))
            {
                copy.slot = slot;
                const bool colour = mode == 0 || mode == 3;
                WriteSrv(b, copy.texture12.Get(), colour ? DXGI_FORMAT_R8G8B8A8_UNORM_SRGB : DXGI_FORMAT_R16G16B16A16_FLOAT, HeapTextures + slot);
                (colour ? g_colorCopies : g_lightmapCopies)++;
            }
            else
            {
                if (slot != NoSlot)
                    b.freeTextureSlots.push_back(slot);
                copy = AlphaTexture();
                copy.failed = true;
                g_copyFailures++;
            }
            it = copies.emplace(key, std::move(copy)).first;
            if (budget)
            {
                budget->spentMs += NowMs() - started;
                budget->done++;
            }
        }
        it->second.lastUsed = b.frameIndex;
        return it->second.failed ? nullptr : &it->second;
    }

    // The materials this frame's meshes use, copied under the lock (their texture references come along). Unity textures
    // the main thread has let go of are released here, on the render thread.
    void GatherMaterials(const Snapshot& scene, std::unordered_map<int, SceneMaterial>& out)
    {
        std::vector<ComPtr<ID3D11Resource>> release;
        std::lock_guard<std::mutex> lock(g_sceneMutex);
        release.swap(g_texturesToRelease);
        for (const auto& entry : scene.meshes)
        {
            if (!entry.second.surfaces)
                continue;
            for (const Surface& surface : *entry.second.surfaces)
            {
                if (surface.material == 0 || out.count(surface.material) != 0)
                    continue;
                auto it = g_materials.find(surface.material);
                if (it != g_materials.end())
                    out.emplace(surface.material, it->second);
            }
        }
    }

    // Every cut-out texture this frame needs gets its alpha copy (once per texture). D3D11 work: it must run before the
    // D3D11 -> D3D12 signal, so the copies are done when the trace reads them.
    // 0.10.71: new copies within the frame's budget for new work; a mesh never built waits for its alpha copies (UpdateMesh)
    void EnsureAlphaTextures(Bridge& b, const std::unordered_map<int, SceneMaterial>& materials, NewWorkBudget& budget)
    {
        for (const auto& entry : materials)
        {
            const SceneMaterial& material = entry.second;
            if (!material.alphaTest || !material.texture)
                continue;
            auto it = b.alphaTextures.find(material.textureKey);
            if (it == b.alphaTextures.end())
            {
                if (!budget.Allow())
                {
                    budget.deferredCopies++;
                    continue;
                }
                const double started = NowMs();
                AlphaTexture copy;
                const UINT slot = TakeSlot(b.freeTextureSlots);
                if (slot != NoSlot && ExtractAlpha(b, material, copy))
                {
                    copy.slot = slot;
                    WriteSrv(b, copy.texture12.Get(), DXGI_FORMAT_R8_UNORM, HeapTextures + slot);
                }
                else
                {
                    if (slot == NoSlot)
                        Log("out of alpha texture slots (%u): further cut-out materials stay opaque", MaxAlphaTextures);
                    else
                        b.freeTextureSlots.push_back(slot);
                    copy = AlphaTexture();
                    copy.failed = true;
                    g_statAlphaFailed++;
                }
                it = b.alphaTextures.emplace(material.textureKey, std::move(copy)).first;
                budget.spentMs += NowMs() - started;
                budget.done++;
            }
            it->second.lastUsed = b.frameIndex;
        }
    }

    // copies no frame has used for a while go (an outfit change, another character)
    void EvictAlphaTextures(Bridge& b)
    {
        for (auto* copies : {&b.alphaTextures, &b.colorTextures, &b.lightmapTextures})
            for (auto it = copies->begin(); it != copies->end();)
            {
                if (b.frameIndex > it->second.lastUsed + AlphaTextureIdleFrames)
                {
                    Discard(b, it->second.readback); // 0.9.78: a read-back in flight
                    Discard(b, it->second.texture12);
                    GiveSlotBack(b, true, it->second.slot);
                    it = copies->erase(it);
                }
                else
                    ++it;
            }
        g_statAlphaTextures = static_cast<int>(b.alphaTextures.size());
    }

    bool EnsureRecordCapacity(Bridge& b, UINT slot, UINT count)
    {
        if (b.records[slot] && b.recordCapacity[slot] >= count)
            return true;
        Discard(b, b.records[slot]);
        b.recordData[slot] = nullptr;
        const UINT capacity = std::max<UINT>(256, count + count / 2);
        if (!CreateUploadBuffer(b.dev12.Get(), static_cast<UINT64>(capacity) * sizeof(GeometryRecord), b.records[slot]))
            return false;
        D3D12_RANGE noRead = {0, 0};
        CHECK(b.records[slot]->Map(0, &noRead, reinterpret_cast<void**>(&b.recordData[slot])));
        b.recordCapacity[slot] = capacity;
        return true;
    }

    // a submesh as this frame traces it: its index range, and its alpha copy (NoTexture = opaque)
    struct ResolvedSurface
    {
        uint32_t firstIndex = 0;
        uint32_t indexCount = 0;
        uint32_t texture = NoTexture;
        uint64_t alphaKey = 0; // 0.9.78: its alpha copy's texture key (the micromaps' bake)
        int alphaSource = 0;   // 0.10.77: 1 = the body's clothing mask (SceneMaterial::alphaSource), not a see-through card
        float cutoff = 0.0f;
        float alphaScale = 1.0f;
        float st[4] = {1.0f, 1.0f, 0.0f, 0.0f};
        // 0.6.6: what a ray sees of it
        uint32_t colorTexture = NoTexture, lightmap = NoTexture, kind = 0;
        float tint[4] = {1.0f, 1.0f, 1.0f, 1.0f};
        float lightmapST[4] = {1.0f, 1.0f, 0.0f, 0.0f};
        uint32_t emissionTexture = NoTexture; // 0.8.8
        float emission[3] = {0.0f, 0.0f, 0.0f};
        float glowLightShare = 1.0f; // 2026-12-13
        float smoothness = 0.0f, metallic = 0.0f, transmission = 0.0f; // 0.9.1
        const std::vector<float>* parts = nullptr;                     // 0.9.45: its material's parts (this frame's copy)
        int material = 0; // the liquid line: the submesh's material id (its wetting)
    };

    // Brings one mesh's bottom-level structure up to date (records the build into the open command list when its
    // vertices, indices or geometry layout changed). One geometry per submesh: opaque ones skip the any-hit shader,
    // cut-out ones (a material with a usable alpha copy) go through it. Returns false only on D3D failures; a mesh that
    // cannot be used is skipped (usable). surfaces: the geometries in build order, for the records.
bool UpdateMesh(Bridge& b, UINT slot, int id, const SceneMesh& source, const std::unordered_map<int, SceneMaterial>& materials,
                    const std::unordered_map<int, UINT>& lightmapSlots, std::vector<ResolvedSurface>& surfaces, bool& usable, int& builds,
                    NewWorkBudget& budget)
    {
        usable = false;
        surfaces.clear();
        if (!source.vertices || !source.indices)
            return true;
        GpuMesh& mesh = b.meshes[id];
        const std::vector<float>& vertices = *source.vertices;
        const std::vector<uint32_t>& indices = *source.indices;
        const size_t vertexCount = vertices.size() / 3;
        if (vertexCount == 0 || indices.size() < 3 || source.maxIndex >= vertexCount)
            return true;
        // 2026-11-11 (the foliage LOD): the room's meshes' bounds, once per vertex set (they rarely change)
        if (IsRoomMask(source.mask) && mesh.boundsVertexVersion != source.vertexVersion)
        {
            float lo[3] = {vertices[0], vertices[1], vertices[2]}, hi[3] = {vertices[0], vertices[1], vertices[2]};
            for (size_t v = 1; v < vertexCount; v++)
                for (int c = 0; c < 3; c++)
                {
                    lo[c] = std::min(lo[c], vertices[v * 3 + c]);
                    hi[c] = std::max(hi[c], vertices[v * 3 + c]);
                }
            float r2 = 0.0f;
            for (int c = 0; c < 3; c++)
            {
                mesh.boundsCentre[c] = 0.5f * (lo[c] + hi[c]);
                const float h = 0.5f * (hi[c] - lo[c]);
                r2 += h * h;
            }
            mesh.boundsRadius = std::sqrt(r2);
            mesh.boundsVertexVersion = source.vertexVersion;
        }

        // indices: one upload buffer, replaced when the C# side sends new ones (another outfit, another mesh)
        if (!mesh.indexUpload || mesh.indexVersion != source.indexVersion)
        {
            Discard(b, mesh.indexUpload);
            const size_t bytes = indices.size() * sizeof(uint32_t);
            if (!CreateUploadBuffer(b.dev12.Get(), bytes, mesh.indexUpload) || !WriteUpload(mesh.indexUpload.Get(), indices.data(), bytes))
                return false;
            mesh.indexCount = static_cast<UINT>(indices.size() / 3 * 3);
            mesh.indexVersion = source.indexVersion;
        }

        // the submeshes and which of them cut by texture alpha; anything inconsistent: one opaque geometry
        const bool hasUvs = source.uvs && source.uvs->size() == vertexCount * 2;
        bool alphaPending = false; // 0.10.71: a cut-out submesh whose alpha copy is not made yet (the budget)
        if (source.surfaces && !source.surfaces->empty() && source.surfaces->size() <= static_cast<size_t>(MaxSurfaces))
        {
            for (const Surface& s : *source.surfaces)
            {
                if (s.indexCount < 3 || s.indexCount % 3 != 0 || static_cast<uint64_t>(s.firstIndex) + s.indexCount > mesh.indexCount)
                {
                    surfaces.clear();
                    alphaPending = false;
                    break;
                }
                ResolvedSurface r;
                r.firstIndex = s.firstIndex;
                r.indexCount = s.indexCount;
                r.material = s.material; // the liquid line
                auto material = hasUvs && s.material != 0 ? materials.find(s.material) : materials.end();
                // 0.8.6: a character material's colour copy (kind bit 3; its ST goes in lightmapST: characters have no lightmap)
                // 2026-11-12 (generality review G37 / G62): a room material's too when it has one (Koikatsu's colour-mask
                // protocol: a studio prop's three colours by its mask), on a room mesh without a lightmap (the copy's ST takes
                // the lightmap's place); else the room's own copy and tint as before
                const bool lightmapped = IsRoomMask(source.mask) && source.lightmap >= 0;
                if (material != materials.end() && material->second.characterColor && !lightmapped)
                {
                    auto copy = b.colorTextures.find(material->second.colorKey);
                    if (copy != b.colorTextures.end() && !copy->second.failed && copy->second.slot != NoSlot)
                    {
                        memcpy(r.lightmapST, material->second.colorParams + 12, sizeof(r.lightmapST));
                        r.colorTexture = copy->second.slot;
                        r.kind = 8u;
                    }
                }
                // 0.6.6: a room material's colour copy and tint
                if (r.kind != 8u && material != materials.end() && material->second.color)
                {
                    memcpy(r.tint, material->second.tint, sizeof(r.tint));
                    memcpy(r.st, material->second.st, sizeof(r.st));
                    auto copy = b.colorTextures.find(material->second.textureKey);
                    if (copy != b.colorTextures.end() && !copy->second.failed && copy->second.slot != NoSlot)
                        r.colorTexture = copy->second.slot;
                }
                // 0.9.1: its smoothness, the light it lets through
                if (material != materials.end())
                {
                    r.smoothness = material->second.smoothness;
                    r.metallic = material->second.metallic;
                    r.transmission = material->second.transmission;
                    if (material->second.parts.size() >= 12)
                        r.parts = &material->second.parts;
                }
                // 0.8.8: its glow
                if (material != materials.end() && material->second.hasEmission)
                {
                    memcpy(r.emission, material->second.emission, sizeof(r.emission));
                    r.glowLightShare = material->second.glowLightShare; // 2026-12-13
                    if (material->second.emissionSource)
                    {
                        auto copy = b.colorTextures.find(material->second.emissionKey);
                        if (copy != b.colorTextures.end() && !copy->second.failed && copy->second.slot != NoSlot)
                            r.emissionTexture = copy->second.slot;
                    }
                }
                if (material != materials.end() && material->second.alphaTest && material->second.texture)
                {
                    auto copy = b.alphaTextures.find(material->second.textureKey);
                    if (copy == b.alphaTextures.end())
                        alphaPending = true;
                    else if (!copy->second.failed && copy->second.slot != NoSlot)
                    {
                        r.texture = copy->second.slot;
                        r.alphaKey = material->second.textureKey;
                        r.alphaSource = material->second.alphaSource; // 0.10.77
                        r.cutoff = material->second.cutoff;
                        r.alphaScale = material->second.alphaScale;
                        memcpy(r.st, material->second.st, sizeof(r.st));
                    }
                }
                surfaces.push_back(r);
            }
        }
        // 0.10.71: a mesh never built waits for its alpha copies (the budget left them for later frames): built now it would
        // stand solid, casting a solid shadow, and be built again once they come
        if (alphaPending && !mesh.built)
        {
            budget.deferredMeshes++;
            surfaces.clear();
            return true;
        }
        if (surfaces.empty())
        {
            ResolvedSurface whole;
            whole.indexCount = mesh.indexCount;
            surfaces.push_back(whole);
        }
        // 0.6.6: the room's meshes: their lightmap (with uv1, or uv0 as Unity falls back to)
        const bool hasUv1s = source.uv1s && source.uv1s->size() == vertexCount * 2;
        if (IsRoomMask(source.mask))
        {
            auto lightmap = source.lightmap >= 0 ? lightmapSlots.find(source.lightmap) : lightmapSlots.end();
            for (ResolvedSurface& s : surfaces)
            {
                s.kind = (s.kind & 8u) | 1u | (hasUv1s ? 2u : 0u) | (static_cast<uint32_t>(source.layer & 31) << 8); // 2026-11-12: a colour-mask copy (8) kept
                if (lightmap != lightmapSlots.end() && (hasUv1s || hasUvs))
                {
                    s.lightmap = lightmap->second;
                    memcpy(s.lightmapST, source.lightmapST, sizeof(s.lightmapST));
                }
                if (!hasUvs)
                {
                    s.colorTexture = NoTexture;
                    s.emissionTexture = NoTexture;
                }
            }
        }

        // cut-out submeshes need the mesh's indices and UVs in the shader: a UV buffer and a descriptor slot for both
        // views (a new slot whenever a buffer changes; the old one is reused once frames in flight are done with it)
        const bool cutOut = std::any_of(surfaces.begin(), surfaces.end(), [](const ResolvedSurface& s) { return s.texture != NoTexture; });
        // 0.6.6: so do surfaces a ray reads colour or lightmap from
        const bool shaded = std::any_of(surfaces.begin(), surfaces.end(),
                                        [](const ResolvedSurface& s) {
                                            return s.colorTexture != NoTexture || s.lightmap != NoTexture || s.emissionTexture != NoTexture;
                                        });
        // 2026-11-14 (hair without a main texture - mesh hair coloured by its colour mask - nails, armbands had no
        // slot, so no positions and no normals for their hits: "RT normals ... no descriptor slot 14" with 967 of 1024 free):
        // every mesh with UVs takes a slot - its positions and smooth normals go with it, whether or not a ray reads a texture
        // ([Debug] Every mesh a slot, RTB_SetEveryMeshSlot: off gives the condition before 15ec1b4, for an A/B)
        if (hasUvs && (g_everyMeshSlot.load() || cutOut || shaded))
        {
            if (hasUv1s && (!mesh.uv1Upload || mesh.uv1Version != source.uv1Version))
            {
                Discard(b, mesh.uv1Upload);
                const size_t bytes = source.uv1s->size() * sizeof(float);
                if (!CreateUploadBuffer(b.dev12.Get(), bytes, mesh.uv1Upload) || !WriteUpload(mesh.uv1Upload.Get(), source.uv1s->data(), bytes))
                    return false;
                mesh.uv1Version = source.uv1Version;
            }
            if (!mesh.uvUpload || mesh.uvVersion != source.uvVersion)
            {
                Discard(b, mesh.uvUpload);
                const size_t bytes = source.uvs->size() * sizeof(float);
                if (!CreateUploadBuffer(b.dev12.Get(), bytes, mesh.uvUpload) || !WriteUpload(mesh.uvUpload.Get(), source.uvs->data(), bytes))
                    return false;
                mesh.uvVersion = source.uvVersion;
            }
            const uint64_t uv1Version = hasUv1s ? mesh.uv1Version : 0;
            // 0.7.1: the positions (the normal where a ray lands)
            // 0.9.52: followed by the smooth vertex normals (PositionsAndNormals). 0.9.55: every mesh whose vertices the CPU
            // holds, not only the room's: a character's rigid accessories and its baked face and hair (blend shapes) had no
            // normals for their hits (RT normals: characters 114 of 187, the face among those without)
            const bool cpuPositions = !source.skin;
            if (cpuPositions && (!mesh.positionUpload || mesh.positionVersion != source.vertexVersion || mesh.positionIndexVersion != source.indexVersion))
            {
                // 0.10.71: the same triangles with their seam groups kept (a baked face's new expression) are cheap and made
                // here; the first time, or new triangles, go to the workers (MeshNormals.h), and until the result is back the
                // mesh is traced without positions (its triangles' own normals)
                const bool sameTriangles = mesh.positionUpload && mesh.positionIndexVersion == source.indexVersion && mesh.seams.made &&
                                           mesh.seams.vertexCount == vertexCount;
                std::vector<float> both;
                bool have = false;
                if (sameTriangles || !b.normals)
                {
                    if (!sameTriangles)
                        mesh.seams.made = false;
                    both = PositionsAndNormals(vertices, indices, &mesh.seams);
                    have = true;
                    b.readyNormals.erase(id); // a worker's result for older vertices, if any
                }
                else
                {
                    auto ready = b.readyNormals.find(id);
                    if (ready != b.readyNormals.end() && ready->second.vertexVersion == source.vertexVersion &&
                        ready->second.indexVersion == source.indexVersion)
                    {
                        if (!ready->second.both.empty() && ready->second.both.size() == vertexCount * 6)
                        {
                            both = std::move(ready->second.both);
                            mesh.seams = std::move(ready->second.seams);
                            have = true;
                        }
                        b.readyNormals.erase(ready);
                        if (have)
                            mesh.normalsAsked = false; // 2026-11-13: answered - a later rebuild that needs them asks again (an
                                                       // answer that could not be used is not asked for again: it would loop)
                    }
                    else
                    {
                        if (ready != b.readyNormals.end())
                        {
                            // 2026-11-13 (a check of the skin line's missing normals: a nightgown with cloth, and
                            // most hair and accessories in an H room, had none for as long as they were on): an answer made for
                            // older vertices of the same triangles still brings what the workers are for - the seam groups,
                            // which follow the triangles, not where the vertices are (MeshNormals.h). A mesh posed on the CPU
                            // (cloth, a mesh the GPU cannot skin) has new vertices every frame: no answer ever matched its
                            // very vertices, each was thrown away as stale and asked again, and it was traced without normals
                            // for good. Its seams taken, this frame's normals are made here as for a baked face's next
                            // expression, and from the next frame on the cheap path above (sameTriangles) holds
                            if (ready->second.indexVersion == source.indexVersion && ready->second.seams.made &&
                                ready->second.seams.vertexCount == vertexCount)
                            {
                                mesh.seams = std::move(ready->second.seams);
                                both = PositionsAndNormals(vertices, indices, &mesh.seams);
                                have = true;
                                mesh.normalsAsked = false;
                            }
                            b.readyNormals.erase(ready); // made for vertices since replaced
                        }
                        if (!have && (!mesh.normalsAsked || mesh.normalsAskedVertex != source.vertexVersion || mesh.normalsAskedIndex != source.indexVersion))
                        {
                            meshnormals::Job job;
                            job.meshId = id;
                            job.vertexVersion = source.vertexVersion;
                            job.indexVersion = source.indexVersion;
                            job.vertices = source.vertices;
                            job.indices = source.indices;
                            b.normals->Submit(std::move(job));
                            mesh.normalsAsked = true;
                            mesh.normalsAskedVertex = source.vertexVersion;
                            mesh.normalsAskedIndex = source.indexVersion;
                        }
                        // the old triangles' positions must not stand in for new ones meanwhile
                        if (mesh.positionUpload && mesh.positionIndexVersion != source.indexVersion)
                        {
                            Discard(b, mesh.prevPositionUpload);
                            Discard(b, mesh.positionUpload);
                            mesh.positionBytes = 0;
                            mesh.prevPositionChanges++;
                        }
                    }
                }
                if (have)
                {
                    // 0.10.42: the buffer it replaces stays as last frame's positions (the same triangles: only when the
                    // indices stay, else none)
                    Discard(b, mesh.prevPositionUpload);
                    if (mesh.positionUpload && mesh.positionIndexVersion == source.indexVersion)
                    {
                        mesh.prevPositionUpload = mesh.positionUpload;
                        mesh.prevPositionBytes = mesh.positionBytes;
                    }
                    mesh.prevPositionChanges++;
                    Discard(b, mesh.positionUpload);
                    const size_t bytes = both.size() * sizeof(float);
                    if (!CreateUploadBuffer(b.dev12.Get(), bytes, mesh.positionUpload) || !WriteUpload(mesh.positionUpload.Get(), both.data(), bytes))
                        return false;
                    mesh.positionVersion = source.vertexVersion;
                    mesh.positionIndexVersion = source.indexVersion;
                    mesh.positionBytes = bytes;
                    mesh.positionUploads++;
                }
            }
            else if (cpuPositions && mesh.positionUpload && mesh.prevPositionUpload.Get() != mesh.positionUpload.Get())
            {
                // 0.10.42: the vertices stayed this frame: last frame's positions are these again
                Discard(b, mesh.prevPositionUpload);
                mesh.prevPositionUpload = mesh.positionUpload;
                mesh.prevPositionBytes = mesh.positionBytes;
                mesh.prevPositionChanges++;
            }
            // 0.9.52: a GPU-skinned mesh's posed positions and normals (world space, the skinning's output) for the hit's normal
            const bool skinnedNormals = !cpuPositions && source.skin && mesh.skinOut && mesh.skinReady && mesh.skinHasNormals;
            const bool positions = (cpuPositions && mesh.positionUpload) || skinnedNormals; // 0.10.71: not before the first normals
            const uint64_t positionVersion = cpuPositions ? mesh.positionUploads : skinnedNormals ? (mesh.skinOutGeneration | (1ull << 62)) : 0;
            // 0.10.42: last frame's positions (the motion), in the same layout
            ID3D12Resource* prevBuffer = cpuPositions ? mesh.prevPositionUpload.Get()
                                                      : skinnedNormals && mesh.skinPrev && mesh.skinPrevValid ? mesh.skinPrev.Get() : nullptr;
            const UINT64 prevBytes = cpuPositions ? static_cast<UINT64>(mesh.prevPositionBytes) : static_cast<UINT64>(vertexCount) * 24;
            const uint64_t prevVersion = cpuPositions ? mesh.prevPositionChanges : prevBuffer ? (mesh.skinOutGeneration | (1ull << 61)) : 0;
            if (mesh.descriptorSlot == NoSlot || mesh.slotIndexVersion != mesh.indexVersion || mesh.slotUvVersion != mesh.uvVersion ||
                mesh.slotUv1Version != uv1Version || mesh.slotPositionVersion != positionVersion || mesh.hasPositions != positions ||
                mesh.slotPrevVersion != prevVersion)
            {
                // 2026-11-14 (the 1024 mesh slots were used up with 71 meshes in an H room, hair and nails then
                // without normals or alpha in the rays): each rewrite counted by its first reason, CPU-posed or skinned
                {
                    const int why = mesh.descriptorSlot == NoSlot ? 0 : mesh.slotIndexVersion != mesh.indexVersion ? 1
                                  : mesh.slotUvVersion != mesh.uvVersion ? 2 : mesh.slotUv1Version != uv1Version ? 3
                                  : mesh.slotPositionVersion != positionVersion ? 4 : mesh.hasPositions != positions ? 5 : 6;
                    g_slotRewrites[(cpuPositions ? 0 : 7) + why]++;
                }
                GiveSlotBack(b, false, mesh.descriptorSlot);
                mesh.descriptorSlot = TakeSlot(b.freeMeshSlots);
                if (mesh.descriptorSlot != NoSlot)
                {
                    WriteRawSrv(b, mesh.indexUpload.Get(), static_cast<UINT64>(indices.size()) * sizeof(uint32_t), HeapMeshIndices + mesh.descriptorSlot);
                    WriteRawSrv(b, mesh.uvUpload.Get(), static_cast<UINT64>(source.uvs->size()) * sizeof(float), HeapMeshUVs + mesh.descriptorSlot);
                    WriteRawSrv(b, hasUv1s ? mesh.uv1Upload.Get() : nullptr, hasUv1s ? static_cast<UINT64>(source.uv1s->size()) * sizeof(float) : 0,
                                HeapMeshUV1s + mesh.descriptorSlot);
                    WriteRawSrv(b, cpuPositions ? mesh.positionUpload.Get() : skinnedNormals ? mesh.skinOut.Get() : nullptr,
                                cpuPositions ? static_cast<UINT64>(mesh.positionBytes) : skinnedNormals ? static_cast<UINT64>(vertexCount) * 24 : 0,
                                HeapMeshPositions + mesh.descriptorSlot);
                    WriteRawSrv(b, prevBuffer, prevBuffer ? prevBytes : 0, HeapMeshPrevPositions + mesh.descriptorSlot); // 0.10.42
                    mesh.slotIndexVersion = mesh.indexVersion;
                    mesh.slotUvVersion = mesh.uvVersion;
                    mesh.slotUv1Version = uv1Version;
                    mesh.slotPositionVersion = positionVersion;
                    mesh.slotPrevVersion = prevVersion;
                    mesh.hasPositions = positions;
                }
            }
            if (mesh.descriptorSlot == NoSlot)
                for (ResolvedSurface& s : surfaces)
                {
                    s.texture = NoTexture; // out of mesh slots: opaque, and no colour / lightmap / glow map
                    s.colorTexture = NoTexture;
                    s.lightmap = NoTexture;
                    s.emissionTexture = NoTexture;
                }
            else if (positions)
                for (ResolvedSurface& s : surfaces)
                    s.kind |= 4u;
        }
        else
            for (ResolvedSurface& s : surfaces)
            {
                s.texture = NoTexture;
                s.colorTexture = NoTexture;
                s.lightmap = NoTexture;
            }

        // the geometry layout (ranges, opaque or cut-out): a change needs a rebuild
        std::vector<uint64_t> layout;
        layout.reserve(surfaces.size());
        for (const ResolvedSurface& s : surfaces)
            layout.push_back((static_cast<uint64_t>(s.firstIndex) << 34) | (static_cast<uint64_t>(s.indexCount) << 2) | (s.transmission > 0.0f ? 2u : 0u) |
                             (s.texture != NoTexture ? 1u : 0u));

        // 0.9.78: the cut-out submeshes' opacity micromaps: in use once baked for exactly these submeshes, alpha copies and
        // UVs; a bake is asked for once the alpha copies are on the CPU (until it is done the any-hit shader does it all)
        const GpuOmm* ommInUse = nullptr;
        uint64_t ommKey = 0;
        if (b.ommSupported && b.baker && g_ommEnabled.load() && hasUvs)
        {
            uint64_t key = 1469598103934665603ull;
            auto mix = [&key](uint64_t v) { key = (key ^ v) * 1099511628211ull; };
            mix(source.indexVersion);
            mix(source.uvVersion);
            mix(surfaces.size());
            bool any = false;
            for (size_t i = 0; i < surfaces.size(); i++)
            {
                const ResolvedSurface& r = surfaces[i];
                if (r.texture == NoTexture || r.alphaKey == 0 || r.firstIndex % 3 != 0)
                    continue;
                any = true;
                uint32_t bits[7] = {};
                memcpy(&bits[0], &r.cutoff, 4);
                memcpy(&bits[1], &r.alphaScale, 4);
                memcpy(&bits[2], r.st, 16);
                bits[6] = r.transmission > 0.0f || r.parts ? 1u : 0u;
                mix(i);
                mix(r.firstIndex);
                mix(r.indexCount);
                mix(r.alphaKey);
                for (uint32_t v : bits)
                    mix(v);
            }
            if (any)
            {
                ommKey = key == 0 ? 1 : key;
                GpuOmm& omm = b.omms[id];
                if (omm.key == ommKey && omm.indices && omm.surfaceUsed.size() == surfaces.size())
                    ommInUse = &omm;
                else if (omm.pendingKey != ommKey)
                {
                    omm::BakeJob job;
                    job.meshId = id;
                    job.key = ommKey;
                    job.indices = source.indices;
                    job.uvs = source.uvs;
                    job.triangleCount = mesh.indexCount / 3;
                    job.surfaceCount = static_cast<uint32_t>(surfaces.size());
                    bool ready = true;
                    for (size_t i = 0; i < surfaces.size(); i++)
                    {
                        const ResolvedSurface& r = surfaces[i];
                        if (r.texture == NoTexture || r.alphaKey == 0 || r.firstIndex % 3 != 0)
                            continue;
                        auto copy = b.alphaTextures.find(r.alphaKey);
                        if (copy == b.alphaTextures.end() || copy->second.failed)
                            continue;
                        if (!copy->second.cpu)
                        {
                            copy->second.wantCpu = true;
                            ready = false;
                            continue;
                        }
                        omm::SurfaceInput in;
                        in.surface = static_cast<uint32_t>(i);
                        in.firstIndex = r.firstIndex;
                        in.indexCount = r.indexCount;
                        in.alpha = copy->second.cpu;
                        in.alphaKey = r.alphaKey;
                        in.cutoff = r.cutoff;
                        in.alphaScale = r.alphaScale;
                        memcpy(in.st, r.st, sizeof(in.st));
                        in.allowOpaque = !(r.transmission > 0.0f || r.parts);
                        job.surfaces.push_back(std::move(in));
                    }
                    if (ready && !job.surfaces.empty())
                    {
                        omm.pendingKey = ommKey;
                        b.baker->Submit(std::move(job));
                    }
                }
            }
        }
        const uint64_t ommBuildKey = ommInUse ? ommKey : 0;

        // 0.9.0: a GPU-skinned mesh's vertices are what the skinning posed (this frame or before); one the skinning cannot pose
        // yet (no palette) is left out rather than standing in its rest pose
        const bool gpuSkinned = static_cast<bool>(source.skin);
        if (gpuSkinned && (!mesh.skinReady || !mesh.skinOut))
            return true;
        const bool topologyChanged = !mesh.built || mesh.builtIndexVersion != source.indexVersion || mesh.builtLayout != layout ||
                                     mesh.builtVertexCount != static_cast<UINT>(vertexCount) || mesh.builtSkinned != gpuSkinned ||
                                     mesh.builtOmmKey != ommBuildKey;
        const bool moved = gpuSkinned ? mesh.skinnedThisFrame : mesh.builtVertexVersion != source.vertexVersion;
        const bool needBuild = topologyChanged || moved;
        if (needBuild)
        {
            // 0.9.0: the characters' meshes are refitted in place from their new positions (much cheaper than a build), rebuilt
            // when their triangles change and every 60 refits (a refit keeps the old tree, which loosens as the pose drifts);
            // meshes with see-through parts (swinging hair cards overlap more as their tree loosens) every 20
            const bool allowUpdate = !IsRoomMask(source.mask);
            const bool seeThrough = std::any_of(surfaces.begin(), surfaces.end(), [](const ResolvedSurface& s) { return s.texture != NoTexture; });
            // 2026-11-11 (M1, the 17-character GPU hang: the frame's first DispatchRays ran over 2 s): a mesh's first trees are
            // built from whatever pose it had as it arrived (bones still settling, a character placed after loading), and a
            // refit keeps that tree's shape however far the pose then moves; every ray crossing a tree loosened that way visits
            // most of its triangles. The first rebuilds come after 1, 2, 4 and 8 refits, then every 20 / 60 as before
            const int refitLimit = mesh.fullBuilds < 4 ? (1 << mesh.fullBuilds) : (seeThrough ? 20 : 60);
            const bool refit = !topologyChanged && allowUpdate && mesh.builtAllowUpdate && mesh.refits < refitLimit && !g_noRefit.load();
            D3D12_GPU_VIRTUAL_ADDRESS vertexAddress = 0;
            if (gpuSkinned)
                vertexAddress = mesh.skinOut->GetGPUVirtualAddress();
            else
            {
                ComPtr<ID3D12Resource>& upload = mesh.vertexUpload[slot];
                if (!upload || mesh.vertexCapacity[slot] < vertexCount)
                {
                    Discard(b, upload);
                    const UINT capacity = static_cast<UINT>(std::max<size_t>(vertexCount + vertexCount / 4, 256));
                    if (!CreateUploadBuffer(b.dev12.Get(), static_cast<UINT64>(capacity) * 3 * sizeof(float), upload))
                        return false;
                    mesh.vertexCapacity[slot] = capacity;
                }
                if (!WriteUpload(upload.Get(), vertices.data(), vertexCount * 3 * sizeof(float)))
                    return false;
                vertexAddress = upload->GetGPUVirtualAddress();
            }

            // one geometry per submesh, all on the same vertex and index buffers (GeometryIndex() = position here)
            std::vector<D3D12_RAYTRACING_GEOMETRY_DESC> geometries(surfaces.size());
            // 0.9.78: the cut-out ones with micromaps: their triangles and links (pointed to by the geometry descriptions)
            std::vector<D3D12_RAYTRACING_GEOMETRY_TRIANGLES_DESC> ommTriangles(surfaces.size());
            std::vector<D3D12_RAYTRACING_GEOMETRY_OMM_LINKAGE_DESC> ommLinks(surfaces.size());
            for (size_t i = 0; i < surfaces.size(); i++)
            {
                D3D12_RAYTRACING_GEOMETRY_DESC& geometry = geometries[i];
                geometry.Type = D3D12_RAYTRACING_GEOMETRY_TYPE_TRIANGLES;
                // 0.9.1: surfaces letting light through go through the any-hit shader too (once per hit: it multiplies)
                geometry.Flags = surfaces[i].transmission > 0.0f ? D3D12_RAYTRACING_GEOMETRY_FLAG_NO_DUPLICATE_ANYHIT_INVOCATION
                                 : surfaces[i].texture != NoTexture ? D3D12_RAYTRACING_GEOMETRY_FLAG_NONE : D3D12_RAYTRACING_GEOMETRY_FLAG_OPAQUE;
                geometry.Triangles.VertexBuffer.StartAddress = vertexAddress;
                geometry.Triangles.VertexBuffer.StrideInBytes = 3 * sizeof(float);
                geometry.Triangles.VertexFormat = DXGI_FORMAT_R32G32B32_FLOAT;
                geometry.Triangles.VertexCount = static_cast<UINT>(vertexCount);
                geometry.Triangles.IndexBuffer = mesh.indexUpload->GetGPUVirtualAddress() + static_cast<UINT64>(surfaces[i].firstIndex) * sizeof(uint32_t);
                geometry.Triangles.IndexCount = surfaces[i].indexCount;
                geometry.Triangles.IndexFormat = DXGI_FORMAT_R32_UINT;
                if (ommInUse && i < ommInUse->surfaceUsed.size() && ommInUse->surfaceUsed[i] && surfaces[i].texture != NoTexture &&
                    surfaces[i].firstIndex % 3 == 0)
                {
                    ommTriangles[i] = geometry.Triangles;
                    D3D12_RAYTRACING_GEOMETRY_OMM_LINKAGE_DESC& link = ommLinks[i];
                    link.OpacityMicromapIndexBuffer.StartAddress = ommInUse->indices->GetGPUVirtualAddress() +
                                                                   static_cast<UINT64>(surfaces[i].firstIndex / 3) * sizeof(int32_t);
                    link.OpacityMicromapIndexBuffer.StrideInBytes = sizeof(int32_t);
                    link.OpacityMicromapIndexFormat = DXGI_FORMAT_R32_UINT;
                    link.OpacityMicromapBaseLocation = 0;
                    link.OpacityMicromapArray = ommInUse->array ? ommInUse->array->GetGPUVirtualAddress() : 0;
                    geometry.Type = D3D12_RAYTRACING_GEOMETRY_TYPE_OMM_TRIANGLES;
                    geometry.OmmTriangles.pTriangles = &ommTriangles[i];
                    geometry.OmmTriangles.pOmmLinkage = &link;
                }
            }
            D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS inputs = {};
            inputs.Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL;
            inputs.Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_BUILD |
                           (allowUpdate ? D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_ALLOW_UPDATE : D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_NONE);
            inputs.NumDescs = static_cast<UINT>(geometries.size());
            inputs.DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY;
            inputs.pGeometryDescs = geometries.data();
            D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO info = {};
            b.dev12->GetRaytracingAccelerationStructurePrebuildInfo(&inputs, &info);
            if (info.ResultDataMaxSizeInBytes == 0)
                return true; // the driver refuses this geometry: leave it out
            const UINT64 blasSize = Align(info.ResultDataMaxSizeInBytes, AsAlignment);
            const UINT64 scratchSize = Align(std::max<UINT64>(std::max(info.ScratchDataSizeInBytes, info.UpdateScratchDataSizeInBytes), 1), AsAlignment);
            if (refit && (!mesh.blas || mesh.blasCapacity < blasSize))
                return true; // cannot happen (same inputs); never refit into a structure that moved
            if (!mesh.blas || mesh.blasCapacity < blasSize)
            {
                Discard(b, mesh.blas);
                if (!CreateUavBuffer(b.dev12.Get(), blasSize + blasSize / 4, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE, mesh.blas))
                    return false;
                mesh.blasCapacity = blasSize + blasSize / 4;
                mesh.blasMadeFrame = static_cast<UINT>(b.frameIndex);
            }
            if (!mesh.scratch || mesh.scratchCapacity < scratchSize)
            {
                Discard(b, mesh.scratch);
                if (!CreateUavBuffer(b.dev12.Get(), scratchSize, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, mesh.scratch))
                    return false;
                mesh.scratchCapacity = scratchSize;
            }
            D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC build = {};
            build.DestAccelerationStructureData = mesh.blas->GetGPUVirtualAddress();
            build.Inputs = inputs;
            build.ScratchAccelerationStructureData = mesh.scratch->GetGPUVirtualAddress();
            if (refit)
            {
                build.Inputs.Flags |= D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PERFORM_UPDATE;
                build.SourceAccelerationStructureData = mesh.blas->GetGPUVirtualAddress();
            }
            b.list->BuildRaytracingAccelerationStructure(&build, 0, nullptr);
            mesh.blasBuiltFrame = static_cast<UINT>(b.frameIndex);
            mesh.built = true;
            mesh.builtVertexVersion = source.vertexVersion;
            mesh.builtIndexVersion = source.indexVersion;
            mesh.builtLayout = std::move(layout);
            mesh.builtVertexCount = static_cast<UINT>(vertexCount);
            mesh.builtAllowUpdate = allowUpdate;
            mesh.builtSkinned = gpuSkinned;
            mesh.builtOmmKey = ommBuildKey;
            mesh.refits = refit ? mesh.refits + 1 : 0;
            if (refit)
                g_statRefits++;
            else
            {
                builds++;
                mesh.fullBuilds++;
            }
        }
        usable = mesh.built;
        return true;
    }

    // 0.9.0: GPU skinning. The skinned meshes whose skin or pose changed are posed on the GPU before the bottom levels are
    // brought up to date (UpdateMesh then refits them from the posed positions). New skins go up once (rest positions,
    // influences, slots into default buffers); the palettes of this frame go into this slot's upload buffer.
    bool SkinMeshes(Bridge& b, UINT slot, const Snapshot& scene, NewWorkBudget& budget)
    {
        struct Job
        {
            GpuMesh* mesh;
            UINT vertices, slots, bones;
            UINT64 paletteOffset;
            UINT morphShapes; // 2026-11-11: 0 none
            const std::vector<float>* weights;
            UINT64 weightsOffset;
        };
        std::vector<Job> jobs;
        std::vector<D3D12_RESOURCE_BARRIER> uploaded, toWrite, toRead;
        std::vector<GpuMesh*> lastPoses; // 0.10.42: skinOut into skinPrev before the skinning
        std::unordered_map<int, UINT64> paletteOffsets;
        std::vector<float> paletteData;
        for (const auto& entry : scene.meshes)
        {
            const SceneMesh& source = entry.second;
            GpuMesh& mesh = b.meshes[entry.first];
            mesh.skinnedThisFrame = false;
            if (!source.skin)
            {
                if (mesh.skinOut)
                {
                    Discard(b, mesh.skinRest);
                    Discard(b, mesh.skinInfluences);
                    Discard(b, mesh.skinSlots);
                    Discard(b, mesh.skinOut);
                    Discard(b, mesh.skinPrev); // 0.10.42
                    mesh.skinPrevValid = false;
                    mesh.skinReady = false;
                }
                if (mesh.morphOffsets)
                {
                    Discard(b, mesh.morphOffsets);
                    Discard(b, mesh.morphEntries);
                    mesh.morphShapes = 0;
                }
                continue;
            }
            const SkinData& skin = *source.skin;
            auto palette = scene.palettes.find(source.palette);
            if (!source.vertices || source.vertices->size() / 3 != skin.vertexCount || skin.vertexCount == 0 || palette == scene.palettes.end() ||
                !palette->second.matrices || palette->second.matrices->size() / 12 <= skin.maxBone)
            {
                mesh.skinReady = false; // cannot be posed this frame: left out
                continue;
            }
            // 2026-11-11: the blend shapes, when they fit this skin (else posed without them, as before)
            const MorphData* morphs = source.morphs && source.morphs->vertexCount == skin.vertexCount && source.morphs->shapeCount > 0 &&
                                              source.morphWeights && source.morphWeights->size() == source.morphs->shapeCount
                                          ? source.morphs.get()
                                          : nullptr;
            if (morphs && (!mesh.morphOffsets || mesh.morphDataVersion != source.morphVersion))
            {
                Discard(b, mesh.morphOffsets);
                Discard(b, mesh.morphEntries);
                mesh.morphShapes = 0;
                const void* data[2] = {morphs->offsets.data(), morphs->entries.data()};
                const UINT64 sizes[2] = {morphs->offsets.size() * sizeof(uint32_t), std::max<UINT64>(morphs->entries.size() * sizeof(uint32_t), 28)};
                ComPtr<ID3D12Resource>* targets[2] = {&mesh.morphOffsets, &mesh.morphEntries};
                for (int i = 0; i < 2; i++)
                {
                    ComPtr<ID3D12Resource> upload;
                    const size_t bytes = i == 1 ? morphs->entries.size() * sizeof(uint32_t) : static_cast<size_t>(sizes[i]);
                    if (!CreateUploadBuffer(b.dev12.Get(), sizes[i], upload) || (bytes > 0 && !WriteUpload(upload.Get(), data[i], bytes)) ||
                        !CreateBuffer(b.dev12.Get(), sizes[i], D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST, *targets[i]))
                        return false;
                    b.list->CopyBufferRegion(targets[i]->Get(), 0, upload.Get(), 0, sizes[i]);
                    uploaded.push_back(Transition(targets[i]->Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE));
                    Discard(b, upload);
                }
                mesh.morphDataVersion = source.morphVersion;
                mesh.morphShapes = morphs->shapeCount;
                mesh.skinnedMorphWeights = 0; // posed again with them
            }
            else if (!morphs && mesh.morphOffsets)
            {
                Discard(b, mesh.morphOffsets);
                Discard(b, mesh.morphEntries);
                mesh.morphShapes = 0;
                mesh.skinnedMorphWeights = 0;
            }
            const bool morphed = morphs && mesh.morphOffsets && mesh.morphEntries;
            const uint64_t weightsVersion = morphed ? source.morphWeightsVersion : 0;
            // the skin on the GPU (again when it or the rest pose changed). 2026-11-12: and again when its smooth normals come
            // after it went in without them (overdue, below): it stayed on its triangles' own normals for good - flat, faceted hits
            // on a whole body (Vulpisfoglia's back-lit fingers: the light through them in facets, as the chords took the facets)
            bool lateNormals = false;
            if (mesh.skinRest && !mesh.skinHasNormals && b.normals && mesh.skinDataVersion == source.skinVersion &&
                mesh.skinVertexVersion == source.vertexVersion && source.indices && !source.indices->empty())
            {
                auto late = b.readyNormals.find(entry.first);
                lateNormals = late != b.readyNormals.end() && late->second.vertexVersion == source.vertexVersion &&
                              late->second.indexVersion == source.indexVersion;
            }
            if (!mesh.skinRest || mesh.skinDataVersion != source.skinVersion || mesh.skinVertexVersion != source.vertexVersion || lateNormals)
            {
                // 0.9.52: the rest positions followed by their smooth normals, posed together (the hit's normal on characters:
                // until now none, the reflections took it from the half-size depth: a smeared mirror)
                bool withNormals = source.indices && !source.indices->empty();
                // 0.10.71: new work (17 characters bring hundreds of skinned meshes at once): the normals from the workers,
                // the buffers within the frame's budget; until both are there the mesh is left out
                std::vector<float> rest;
                bool restReady = !withNormals || !b.normals;
                // 2026-11-13 (the skin line: after an outfit change and a pose, one character's body, face and teeth lost their
                // normals in the rays for good, "RT normals: characters 10 of 45"): a new skin over the same vertices and the
                // same triangles keeps the rest buffer it has - the positions and the smooth normals depend on those alone. Each
                // RTB_SetSkin counts as a new skin, and an outfit change that takes most of a character's bones away renews her
                // bone table (the plugin's CharacterBones.Epoch), after which every one of her meshes sends its skin again:
                // the body went through the whole rebuild, found no normals ready (its own had been used when it first came),
                // was never asked again (asked already, for those very vertices), and went in after 30 frames without them.
                // Kept, it is not left out of the rays meanwhile either. A rest buffer without normals where they are wanted is
                // not kept: it goes the whole way, and the workers are asked again (normalsAsked is cleared once answered)
                const bool restKept = mesh.skinRest && mesh.skinVertexVersion == source.vertexVersion &&
                                      mesh.skinRestIndexVersion == source.indexVersion && !lateNormals &&
                                      (mesh.skinHasNormals || !withNormals || !b.normals);
                if (restKept)
                {
                    withNormals = mesh.skinHasNormals;
                    restReady = true;
                }
                // 2026-11-11 (the skin line): a skinned mesh left waiting 30 frames goes in now, without its smooth normals if
                // they have not come. Vulpisfoglia's body (9823 vertices) waited for good on the beach - one mesh deferred every
                // frame, no normals queued - and stood in the rays in its rest pose at the world's origin: the whole body was
                // missing from the rays (no shadows on itself, occlusion, bounce light, light through it, reflections' surface;
                // the bikini string behind her belly seen through it). Its hits then take the triangles' own normals
                // 2026-11-14 (the route: entering a map with 17 characters, render events of 336 - 539 ms in "skinning"): every mesh
                // that came with the map waited the same 30 frames, then all went past the budget in one frame. Overdue ones now
                // have three budgets a frame between them; the rest wait on, first in line
                const bool overdue = lateNormals || // late normals: in now, never left out meanwhile
                                     (mesh.skinWaitFrames > 30 && budget.spentMs < budget.limitMs * 3.0);
                if (!restReady && overdue)
                {
                    auto ready = b.readyNormals.find(entry.first);
                    if (ready == b.readyNormals.end() || ready->second.vertexVersion != source.vertexVersion ||
                        ready->second.indexVersion != source.indexVersion)
                    {
                        withNormals = false;
                        restReady = true;
                    }
                }
                if (!restReady)
                {
                    auto ready = b.readyNormals.find(entry.first);
                    if (ready != b.readyNormals.end() && ready->second.vertexVersion == source.vertexVersion &&
                        ready->second.indexVersion == source.indexVersion)
                    {
                        if (!budget.Allow() && !overdue)
                        {
                            budget.deferredMeshes++;
                            mesh.skinReady = false;
                            mesh.skinWaitFrames++;
                            continue; // kept for a later frame
                        }
                        if (ready->second.both.size() == static_cast<size_t>(skin.vertexCount) * 6)
                        {
                            rest = std::move(ready->second.both);
                            mesh.normalsAsked = false; // 2026-11-13: answered - a later rebuild that needs them asks again
                        }
                        else
                            withNormals = false; // could not be made: positions only (not asked again: it would loop)
                        b.readyNormals.erase(ready);
                        restReady = true;
                    }
                    else
                    {
                        if (ready != b.readyNormals.end())
                            b.readyNormals.erase(ready);
                        if (!mesh.normalsAsked || mesh.normalsAskedVertex != source.vertexVersion || mesh.normalsAskedIndex != source.indexVersion)
                        {
                            meshnormals::Job job;
                            job.meshId = entry.first;
                            job.vertexVersion = source.vertexVersion;
                            job.indexVersion = source.indexVersion;
                            job.vertices = source.vertices;
                            job.indices = source.indices;
                            b.normals->Submit(std::move(job));
                            mesh.normalsAsked = true;
                            mesh.normalsAskedVertex = source.vertexVersion;
                            mesh.normalsAskedIndex = source.indexVersion;
                        }
                        budget.deferredMeshes++;
                        mesh.skinReady = false;
                        mesh.skinWaitFrames++;
                        continue;
                    }
                }
                else if (!budget.Allow() && !overdue)
                {
                    budget.deferredMeshes++;
                    mesh.skinReady = false;
                    mesh.skinWaitFrames++;
                    continue;
                }
                mesh.skinWaitFrames = 0;
                const double uploadStarted = NowMs();
                if (!restKept)
                    Discard(b, mesh.skinRest);
                Discard(b, mesh.skinInfluences);
                Discard(b, mesh.skinSlots);
                Discard(b, mesh.skinOut);
                Discard(b, mesh.skinPrev); // 0.10.42
                mesh.skinPrevValid = false;
                if (!restKept) // kept: the rest buffer as it is (above), only the skin's two buffers new
                {
                    if (!withNormals)
                        rest = *source.vertices;
                    else if (rest.empty())
                        rest = PositionsAndNormals(*source.vertices, *source.indices); // no workers
                }
                const void* data[3] = {rest.data(), skin.influences.data(), skin.slots.data()};
                const UINT64 sizes[3] = {rest.size() * sizeof(float), skin.influences.size() * sizeof(uint32_t),
                                         skin.slots.size() * sizeof(uint32_t)};
                ComPtr<ID3D12Resource>* targets[3] = {&mesh.skinRest, &mesh.skinInfluences, &mesh.skinSlots};
                for (int i = restKept ? 1 : 0; i < 3; i++)
                {
                    ComPtr<ID3D12Resource> upload;
                    if (!CreateUploadBuffer(b.dev12.Get(), sizes[i], upload) || !WriteUpload(upload.Get(), data[i], static_cast<size_t>(sizes[i])) ||
                        !CreateBuffer(b.dev12.Get(), sizes[i], D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST, *targets[i]))
                        return false;
                    b.list->CopyBufferRegion(targets[i]->Get(), 0, upload.Get(), 0, sizes[i]);
                    uploaded.push_back(Transition(targets[i]->Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE));
                    Discard(b, upload);
                }
                if (!CreateUavBuffer(b.dev12.Get(), static_cast<UINT64>(skin.vertexCount) * (withNormals ? 24 : 12), D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
                                     mesh.skinOut))
                    return false;
                // 0.10.42: its last pose (the motion); failing only leaves this mesh without one
                if (!CreateBuffer(b.dev12.Get(), static_cast<UINT64>(skin.vertexCount) * (withNormals ? 24 : 12), D3D12_HEAP_TYPE_DEFAULT,
                                  D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, mesh.skinPrev))
                    mesh.skinPrev.Reset();
                mesh.skinHasNormals = withNormals;
                mesh.skinOutGeneration++;
                mesh.skinOutReadable = false;
                mesh.skinDataVersion = source.skinVersion;
                mesh.skinVertexVersion = source.vertexVersion;
                mesh.skinRestIndexVersion = source.indexVersion;
                mesh.skinnedPose = 0;
                budget.spentMs += NowMs() - uploadStarted;
                budget.done++;
            }
            // 0.10.42: last frame's pose kept before this frame's skinning, every frame (a mesh not posed again then holds the
            // same pose twice: no motion)
            if (mesh.skinPrev && mesh.skinOutReadable && mesh.skinReady)
                lastPoses.push_back(&mesh);
            if (mesh.skinReady && mesh.skinnedPose == palette->second.version && mesh.skinnedPalette == source.palette &&
                mesh.skinnedMorphWeights == weightsVersion)
                continue; // posed as it is (bones and blend shape weights)
            // 2026-11-13 (the log: "exception 0xC0000005 in render event 10 at KKS_RTBridgeNative.DLL+0xf1468 (reading
            // 0x0)", symbolised to this function's dispatch on a null skinRest; four times on the minshuku room, the cause not
            // found yet): a mesh whose skin buffers are not all there is not posed this frame - left out, as a deferred one is -
            // instead of ending the bridge, and says once what was missing, for the cause
            if (!mesh.skinRest || !mesh.skinInfluences || !mesh.skinSlots || !mesh.skinOut || (morphed && (!mesh.morphOffsets || !mesh.morphEntries)))
            {
                static std::unordered_set<int> logged;
                if (logged.insert(entry.first).second)
                    Log("skinning: mesh %d left out, its buffers incomplete (rest %d, influences %d, slots %d, out %d, morphs %d/%d of %d; "
                        "skin version %llu of %llu, vertices %llu of %llu, ready %d, waited %d frames, has normals %d)",
                        entry.first, mesh.skinRest ? 1 : 0, mesh.skinInfluences ? 1 : 0, mesh.skinSlots ? 1 : 0, mesh.skinOut ? 1 : 0,
                        mesh.morphOffsets ? 1 : 0, mesh.morphEntries ? 1 : 0, morphed ? 1 : 0,
                        static_cast<unsigned long long>(mesh.skinDataVersion), static_cast<unsigned long long>(source.skinVersion),
                        static_cast<unsigned long long>(mesh.skinVertexVersion), static_cast<unsigned long long>(source.vertexVersion),
                        mesh.skinReady ? 1 : 0, mesh.skinWaitFrames, mesh.skinHasNormals ? 1 : 0);
                mesh.skinReady = false;
                continue;
            }
            auto offset = paletteOffsets.find(source.palette);
            if (offset == paletteOffsets.end())
            {
                const size_t start = (paletteData.size() + 63) / 64 * 64; // 256-byte aligned
                paletteData.resize(start + palette->second.matrices->size());
                std::copy(palette->second.matrices->begin(), palette->second.matrices->end(), paletteData.begin() + static_cast<std::ptrdiff_t>(start));
                offset = paletteOffsets.emplace(source.palette, static_cast<UINT64>(start) * sizeof(float)).first;
            }
            jobs.push_back({&mesh, skin.vertexCount, skin.slotCount, static_cast<UINT>(palette->second.matrices->size() / 12), offset->second,
                            morphed ? morphs->shapeCount : 0u, morphed ? source.morphWeights.get() : nullptr, 0});
            mesh.skinnedMorphWeights = weightsVersion;
            if (mesh.skinOutReadable)
                toWrite.push_back(Transition(mesh.skinOut.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS));
            toRead.push_back(Transition(mesh.skinOut.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE));
            mesh.skinOutReadable = true;
            mesh.skinnedPose = palette->second.version;
            mesh.skinnedPalette = source.palette;
            mesh.skinnedThisFrame = true;
            mesh.skinReady = true;
        }
        if (!uploaded.empty())
            b.list->ResourceBarrier(static_cast<UINT>(uploaded.size()), uploaded.data());
        if (!lastPoses.empty())
        {
            std::vector<D3D12_RESOURCE_BARRIER> toCopy, fromCopy;
            for (GpuMesh* m : lastPoses)
            {
                toCopy.push_back(Transition(m->skinOut.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COPY_SOURCE));
                toCopy.push_back(Transition(m->skinPrev.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COPY_DEST));
                fromCopy.push_back(Transition(m->skinOut.Get(), D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE));
                fromCopy.push_back(Transition(m->skinPrev.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE));
            }
            b.list->ResourceBarrier(static_cast<UINT>(toCopy.size()), toCopy.data());
            for (GpuMesh* m : lastPoses)
            {
                b.list->CopyResource(m->skinPrev.Get(), m->skinOut.Get());
                m->skinPrevValid = true;
            }
            b.list->ResourceBarrier(static_cast<UINT>(fromCopy.size()), fromCopy.data());
        }
        if (jobs.empty())
            return true;
        // 2026-11-11: the blend shape weights after the palettes, each 256-byte aligned (a root SRV's address)
        for (Job& job : jobs)
            if (job.weights)
            {
                const size_t start = (paletteData.size() + 63) / 64 * 64;
                paletteData.resize(start + job.weights->size());
                std::copy(job.weights->begin(), job.weights->end(), paletteData.begin() + static_cast<std::ptrdiff_t>(start));
                job.weightsOffset = static_cast<UINT64>(start) * sizeof(float);
            }
        const UINT64 paletteBytes = paletteData.size() * sizeof(float);
        if (!b.paletteUpload[slot] || b.paletteCapacity[slot] < paletteBytes)
        {
            Discard(b, b.paletteUpload[slot]);
            const UINT64 capacity = std::max<UINT64>(paletteBytes + paletteBytes / 2, 64 * 1024);
            if (!CreateUploadBuffer(b.dev12.Get(), capacity, b.paletteUpload[slot]))
                return false;
            b.paletteCapacity[slot] = capacity;
        }
        if (!WriteUpload(b.paletteUpload[slot].Get(), paletteData.data(), static_cast<size_t>(paletteBytes)))
            return false;
        if (!toWrite.empty())
            b.list->ResourceBarrier(static_cast<UINT>(toWrite.size()), toWrite.data());
        b.list->SetComputeRootSignature(b.skinRootSignature.Get());
        b.list->SetPipelineState(b.skinPipeline.Get());
        const D3D12_GPU_VIRTUAL_ADDRESS palettes = b.paletteUpload[slot]->GetGPUVirtualAddress();
        for (const Job& job : jobs)
        {
            const UINT constants[5] = {job.vertices, job.slots, job.bones, job.mesh->skinHasNormals ? 1u : 0u, job.morphShapes};
            b.list->SetComputeRoot32BitConstants(0, 5, constants, 0);
            b.list->SetComputeRootShaderResourceView(1, job.mesh->skinRest->GetGPUVirtualAddress());
            b.list->SetComputeRootShaderResourceView(2, job.mesh->skinInfluences->GetGPUVirtualAddress());
            b.list->SetComputeRootShaderResourceView(3, job.mesh->skinSlots->GetGPUVirtualAddress());
            b.list->SetComputeRootShaderResourceView(4, palettes + job.paletteOffset);
            b.list->SetComputeRootUnorderedAccessView(5, job.mesh->skinOut->GetGPUVirtualAddress());
            // 2026-11-11: the blend shapes (without them the rest buffer stands in: never read, MorphShapes 0)
            const bool morphed = job.morphShapes > 0;
            b.list->SetComputeRootShaderResourceView(6, (morphed ? job.mesh->morphOffsets : job.mesh->skinRest)->GetGPUVirtualAddress());
            b.list->SetComputeRootShaderResourceView(7, (morphed ? job.mesh->morphEntries : job.mesh->skinRest)->GetGPUVirtualAddress());
            b.list->SetComputeRootShaderResourceView(8, morphed ? palettes + job.weightsOffset : job.mesh->skinRest->GetGPUVirtualAddress());
            b.list->Dispatch((job.vertices + 63) / 64, 1, 1);
        }
        b.list->ResourceBarrier(static_cast<UINT>(toRead.size()), toRead.data());
        g_statSkinned = static_cast<int>(jobs.size());
        return true;
    }

    bool EnsureInstanceCapacity(Bridge& b, UINT slot, UINT count)
    {
        if (b.instances[slot] && b.instanceCapacity[slot] >= count)
            return true;
        Discard(b, b.instances[slot]);
        b.instanceData[slot] = nullptr;
        const UINT capacity = std::max<UINT>(64, count + count / 2);
        if (!CreateUploadBuffer(b.dev12.Get(), static_cast<UINT64>(capacity) * sizeof(D3D12_RAYTRACING_INSTANCE_DESC), b.instances[slot]))
            return false;
        D3D12_RANGE noRead = {0, 0};
        CHECK(b.instances[slot]->Map(0, &noRead, reinterpret_cast<void**>(&b.instanceData[slot])));
        b.instanceCapacity[slot] = capacity;
        return true;
    }

    // the depth copy and the shadow mask follow the game's depth size; replaced only with the GPU idle (descriptors in the
    // shader-visible heap are rewritten), which happens on a resolution change
    // row-major 4x4 inverse (Gauss-Jordan with partial pivoting); false when singular
    bool Invert4(const float* m, float* out)
    {
        double a[4][8] = {};
        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < 4; c++)
                a[r][c] = m[r * 4 + c];
            a[r][4 + r] = 1.0;
        }
        for (int c = 0; c < 4; c++)
        {
            int pivot = c;
            for (int r = c + 1; r < 4; r++)
                if (std::fabs(a[r][c]) > std::fabs(a[pivot][c]))
                    pivot = r;
            if (std::fabs(a[pivot][c]) < 1e-12)
                return false;
            if (pivot != c)
                for (int k = 0; k < 8; k++)
                    std::swap(a[c][k], a[pivot][k]);
            const double scale = 1.0 / a[c][c];
            for (int k = 0; k < 8; k++)
                a[c][k] *= scale;
            for (int r = 0; r < 4; r++)
                if (r != c && a[r][c] != 0.0)
                {
                    const double f = a[r][c];
                    for (int k = 0; k < 8; k++)
                        a[r][k] -= f * a[c][k];
                }
        }
        for (int r = 0; r < 4; r++)
            for (int c = 0; c < 4; c++)
                out[r * 4 + c] = static_cast<float>(a[r][4 + c]);
        return true;
    }

    // 0.6.0: the occlusion textures, half the depth's size. Failing here only leaves occlusion off.
    void CreateOcclusionTargets(Bridge& b)
    {
        // 2026-11-11 (M1): the screen over rtScale (half size before; a third at 4K is 1280 x 720, the cost of 1440p's half)
        b.rtScale = static_cast<UINT>(std::min(std::max(g_rtScale.load(), 2), 4));
        const UINT width = (b.depthWidth + b.rtScale - 1) / b.rtScale, height = (b.depthHeight + b.rtScale - 1) / b.rtScale;
        D3D12_HEAP_PROPERTIES heap = {};
        heap.Type = D3D12_HEAP_TYPE_DEFAULT;
        D3D12_RESOURCE_DESC desc = {};
        desc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        desc.Width = width;
        desc.Height = height;
        desc.DepthOrArraySize = 1;
        desc.MipLevels = 1;
        desc.Format = DXGI_FORMAT_R8_UNORM;
        desc.SampleDesc.Count = 1;
        desc.Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
        HRESULT hr = b.dev12->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, nullptr,
                                                      IID_PPV_ARGS(&b.aoRaw12));
        desc.Format = DXGI_FORMAT_R16G16B16A16_FLOAT;
        for (int i = 0; i < 2 && SUCCEEDED(hr); i++)
            hr = b.dev12->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, nullptr,
                                                  IID_PPV_ARGS(&b.aoHistory12[i]));
        if (FAILED(hr) || !CreateSharedTexture(b, width, height, DXGI_FORMAT_R8_UNORM, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS,
                                               b.ao11, b.ao12, &b.aoSrv) ||
            !CreateSharedTexture(b, width, height, DXGI_FORMAT_R8G8_UNORM, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS, b.roomAo11,
                                 b.roomAo12, &b.roomAoSrv))
        {
            Log("occlusion textures could not be created (0x%08X): ambient occlusion stays off", static_cast<unsigned>(hr));
            b.aoRaw12.Reset();
            b.aoHistory12[0].Reset();
            b.aoHistory12[1].Reset();
            b.ao12.Reset();
            b.ao11.Reset();
            b.aoSrv.Reset();
            b.roomAo12.Reset();
            b.roomAo11.Reset();
            b.roomAoSrv.Reset();
            return;
        }
        WriteUav(b, b.aoRaw12.Get(), DXGI_FORMAT_R8_UNORM, HeapAORaw);
        WriteUav(b, b.ao12.Get(), DXGI_FORMAT_R8_UNORM, HeapAO);
        WriteUav(b, b.aoHistory12[0].Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapAOHistory);
        WriteUav(b, b.aoHistory12[1].Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapAOHistory + 1);
        WriteUav(b, b.roomAo12.Get(), DXGI_FORMAT_R8G8_UNORM, HeapRoomAO);
        b.prevValid = false;
        // 0.6.6: indirect light textures; failing leaves only it off. 0.9.60: twice as wide: the right half holds where the
        // light came from (directional indirect light, RtShaders.hlsl); the size reported stays the left half's
        desc.Format = DXGI_FORMAT_R16G16B16A16_FLOAT;
        desc.Width = width * 2;
        HRESULT giHr = b.dev12->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, nullptr,
                                                        IID_PPV_ARGS(&b.giRaw12));
        for (int i = 0; i < 2 && SUCCEEDED(giHr); i++)
            giHr = b.dev12->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, nullptr,
                                                    IID_PPV_ARGS(&b.giHistory12[i]));
        desc.Width = width;
        if (SUCCEEDED(giHr) && CreateSharedTexture(b, width * 2, height, DXGI_FORMAT_R16G16B16A16_FLOAT,
                                                   D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS, b.gi11, b.gi12, &b.giSrv))
        {
            WriteUav(b, b.giRaw12.Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapGIRaw);
            WriteUav(b, b.giHistory12[0].Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapGIHistory);
            WriteUav(b, b.giHistory12[1].Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapGIHistory + 1);
            WriteUav(b, b.gi12.Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapGIOut);
            g_giWidth = static_cast<int>(width);
            g_giHeight = static_cast<int>(height);
            g_giSrv = b.giSrv.Get();
        }
        else
        {
            Log("indirect light textures could not be created: indirect light stays off");
            b.giRaw12.Reset();
            b.giHistory12[0].Reset();
            b.giHistory12[1].Reset();
            b.gi12.Reset();
            b.gi11.Reset();
            b.giSrv.Reset();
        }
        // 0.9.1: reflection textures; failing leaves only them off. 0.10.25: the rays' texture twice as wide: the right half
        // holds how far each ray went (the filter's width)
        desc.Width = width * 2;
        HRESULT reflHr = b.dev12->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, nullptr,
                                                          IID_PPV_ARGS(&b.reflRaw12));
        desc.Width = width;
        for (int i = 0; i < 2 && SUCCEEDED(reflHr); i++)
            reflHr = b.dev12->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, nullptr,
                                                      IID_PPV_ARGS(&b.reflHistory12[i]));
        if (SUCCEEDED(reflHr) && CreateSharedTexture(b, width, height, DXGI_FORMAT_R16G16B16A16_FLOAT,
                                                     D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS, b.refl11, b.refl12, &b.reflSrv))
        {
            WriteUav(b, b.reflRaw12.Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapReflRaw);
            WriteUav(b, b.reflHistory12[0].Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapReflHistory);
            WriteUav(b, b.reflHistory12[1].Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapReflHistory + 1);
            WriteUav(b, b.refl12.Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapReflOut);
            g_reflWidth = static_cast<int>(width);
            g_reflHeight = static_cast<int>(height);
            g_reflSrv = b.reflSrv.Get();
        }
        else
        {
            Log("reflection textures could not be created: reflections stay off");
            b.reflRaw12.Reset();
            b.reflHistory12[0].Reset();
            b.reflHistory12[1].Reset();
            b.refl12.Reset();
            b.refl11.Reset();
            b.reflSrv.Reset();
        }
        // 0.10.13: the air's light, at the same half size; failing leaves only it off
        HRESULT fogHr = S_OK;
        for (int i = 0; i < 2 && SUCCEEDED(fogHr); i++)
            fogHr = b.dev12->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, nullptr,
                                                     IID_PPV_ARGS(&b.fogHistory12[i]));
        if (SUCCEEDED(fogHr) && CreateSharedTexture(b, width, height, DXGI_FORMAT_R16G16B16A16_FLOAT,
                                                    D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS, b.fog11, b.fog12, &b.fogSrv))
        {
            WriteUav(b, b.fogHistory12[0].Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapFogHistory);
            WriteUav(b, b.fogHistory12[1].Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapFogHistory + 1);
            WriteUav(b, b.fog12.Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapFogOut);
            g_fogWidth = static_cast<int>(width);
            g_fogHeight = static_cast<int>(height);
            g_fogSrv = b.fogSrv.Get();
        }
        else
        {
            Log("air light textures could not be created: the air's light stays off");
            b.fogHistory12[0].Reset();
            b.fogHistory12[1].Reset();
            b.fog12.Reset();
            b.fog11.Reset();
            b.fogSrv.Reset();
        }
        // 0.10.29: lights 4 - 15 direct, twice as wide (the right half: where the light comes from); failing leaves them with
        // the indirect light
        desc.Width = width * 2;
        HRESULT manyHr = S_OK;
        for (int i = 0; i < 2 && SUCCEEDED(manyHr); i++)
            manyHr = b.dev12->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, nullptr,
                                                      IID_PPV_ARGS(&b.manyHistory12[i]));
        desc.Width = width;
        if (SUCCEEDED(manyHr) && CreateSharedTexture(b, width * 2, height, DXGI_FORMAT_R16G16B16A16_FLOAT,
                                                     D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS, b.many11, b.many12, &b.manySrv))
        {
            WriteUav(b, b.manyHistory12[0].Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapManyLight);
            WriteUav(b, b.manyHistory12[1].Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapManyLight + 1);
            WriteUav(b, b.many12.Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapManyLight + 2);
            g_manyWidth = static_cast<int>(width);
            g_manyHeight = static_cast<int>(height);
            g_manySrv = b.manySrv.Get();
        }
        else
        {
            Log("textures for lights 4 - 15 could not be created: they stay with the indirect light");
            b.manyHistory12[0].Reset();
            b.manyHistory12[1].Reset();
            b.many12.Reset();
            b.many11.Reset();
            b.manySrv.Reset();
        }
        // stage 2 (the skin line): the light through thin skin, half size; failing leaves it off
        if (CreateSharedTexture(b, width, height, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS,
                                b.skinTrans11, b.skinTrans12, &b.skinTransSrv))
        {
            WriteUav(b, b.skinTrans12.Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapSkinTrans);
            g_skinTransWidth = static_cast<int>(width);
            g_skinTransHeight = static_cast<int>(height);
            g_skinTransSrv = b.skinTransSrv.Get();
        }
        else
        {
            Log("the texture for the light through thin skin could not be created: it stays off");
            b.skinTrans12.Reset();
            b.skinTrans11.Reset();
            b.skinTransSrv.Reset();
        }
        // 2026-12-13 (the skin line): the traced subsurface scattering, half size, and its history x2; failing leaves it off (the
        // screen-space one goes on)
        if (CreateSharedTexture(b, width, height, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS,
                                b.skinScatter11, b.skinScatter12, &b.skinScatterSrv) &&
            CreateSharedTexture(b, width, height, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS,
                                b.skinScatterHistory11[0], b.skinScatterHistory12[0], nullptr) &&
            CreateSharedTexture(b, width, height, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS,
                                b.skinScatterHistory11[1], b.skinScatterHistory12[1], nullptr))
        {
            WriteUav(b, b.skinScatter12.Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapSkinScatter);
            WriteUav(b, b.skinScatterHistory12[0].Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapSkinScatter + 1);
            WriteUav(b, b.skinScatterHistory12[1].Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapSkinScatter + 2);
            g_skinScatterWidth = static_cast<int>(width);
            g_skinScatterHeight = static_cast<int>(height);
            g_skinScatterSrv = b.skinScatterSrv.Get();
        }
        else
        {
            Log("the textures for the traced subsurface scattering could not be created: it stays off");
            b.skinScatter12.Reset();
            b.skinScatter11.Reset();
            b.skinScatterSrv.Reset();
            for (int i = 0; i < 2; i++)
            {
                b.skinScatterHistory12[i].Reset();
                b.skinScatterHistory11[i].Reset();
            }
        }
        // 0.10.42: the motion (half size); failing leaves every history reprojected by the camera alone (a zero texture)
        if (SUCCEEDED(b.dev12->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, nullptr,
                                                       IID_PPV_ARGS(&b.motion12))))
            WriteUav(b, b.motion12.Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapMotion);
        else
        {
            Log("the motion texture could not be created: characters' histories follow the camera only");
            b.motion12.Reset();
        }
        // 0.10.43: the characters' smooth normals (half size, packed); failing leaves the depth's normals on them
        {
            D3D12_RESOURCE_DESC normalsDesc = desc;
            normalsDesc.Format = DXGI_FORMAT_R32_UINT;
            if (SUCCEEDED(b.dev12->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &normalsDesc, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, nullptr,
                                                           IID_PPV_ARGS(&b.surfaceNormals12))))
                WriteUav(b, b.surfaceNormals12.Get(), DXGI_FORMAT_R32_UINT, HeapSurfaceNormals);
            else
            {
                Log("the characters' normal texture could not be created: their indirect light keeps the depth's normals");
                b.surfaceNormals12.Reset();
            }
        }
        // 0.10.15: the indirect light's reservoirs (48 bytes a texel, two frames); failing leaves ReSTIR GI off
        const UINT64 reservoirBytes = static_cast<UINT64>(width) * height * GIReservoirBytes;
        if (!CreateUavBuffer(b.dev12.Get(), reservoirBytes, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, b.giReservoirs12[0]) ||
            !CreateUavBuffer(b.dev12.Get(), reservoirBytes, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, b.giReservoirs12[1]))
        {
            Log("indirect light reservoirs could not be created: ReSTIR GI stays off");
            b.giReservoirs12[0].Reset();
            b.giReservoirs12[1].Reset();
        }
        b.giReservoirFrames = 0;
        // 0.10.53: ReSTIR DI's (40 bytes a texel, two frames); failing leaves lights 4 - 15 as 0.10.52 drew them
        const UINT64 diBytes = static_cast<UINT64>(width) * height * DIReservoirBytes;
        if (!CreateUavBuffer(b.dev12.Get(), diBytes, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, b.diReservoirs12[0]) ||
            !CreateUavBuffer(b.dev12.Get(), diBytes, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, b.diReservoirs12[1]))
        {
            Log("direct light reservoirs could not be created: ReSTIR DI stays off");
            b.diReservoirs12[0].Reset();
            b.diReservoirs12[1].Reset();
        }
        b.diReservoirFrames = 0;
        b.aoWidth = width;
        b.aoHeight = height;
        g_rtScaleApplied = static_cast<int>(b.rtScale);
        g_aoWidth = static_cast<int>(width);
        g_aoHeight = static_cast<int>(height);
        g_aoSrv = b.aoSrv.Get();
        Log("ambient occlusion %ux%u", width, height);
    }

    // stage 2 (the skin line): the characters' smoothness per pixel, as their skin's shader works it out (the face's T-zone,
    // lips, nipples, mucosa, sweat, liquid: KKSU_SkinSmoothness), which the reflection rays of a character's pixel are traced
    // with (the material's alone gave the mucosa a 0.45 skin's blurred reflection). Unity's texture is drawn by the skin's
    // pre-pass after this frame's rays (before the opaque objects), so the rays read last frame's, kept to pixels whose
    // distance still matches (ReflectionRayGen). A copy shared with D3D12, like the depth's; none, or a texture not as
    // promised: the materials' smoothness alone
    void EnsureCharacterSmoothness(Bridge& b)
    {
        void* source;
        int width, height;
        {
            std::lock_guard<std::mutex> lock(g_depthMutex);
            source = g_characterSmoothnessSource;
            width = g_characterSmoothnessWidth;
            height = g_characterSmoothnessHeight;
        }
        if (source == b.characterSmoothnessSource)
            return;
        if (b.fenceValue != 0 && !WaitForFence(b, b.fenceValue))
            return;
        b.characterSmoothnessSource = source; // remembered even when rejected, so it is not checked again every frame
        b.characterSmoothnessSourceTexture.Reset();
        b.characterSmoothness11.Reset();
        b.characterSmoothness12.Reset();
        WriteSrv(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapCharacterSmoothness);
        if (!source || width <= 0 || height <= 0)
            return;
        ComPtr<ID3D11Texture2D> sourceTexture;
        if (FAILED(static_cast<ID3D11Resource*>(source)->QueryInterface(IID_PPV_ARGS(&sourceTexture))))
        {
            Log("character smoothness rejected: not a 2D texture");
            return;
        }
        D3D11_TEXTURE2D_DESC desc = {};
        sourceTexture->GetDesc(&desc);
        // Unity's ARGBHalf (2026-11-12, the tissue in zw): R16G16B16A16_TYPELESS or _FLOAT (one copy group)
        if ((desc.Format != DXGI_FORMAT_R16G16B16A16_FLOAT && desc.Format != DXGI_FORMAT_R16G16B16A16_TYPELESS) || desc.Width != static_cast<UINT>(width) ||
            desc.Height != static_cast<UINT>(height) || desc.SampleDesc.Count != 1 || desc.MipLevels != 1 || desc.ArraySize != 1)
        {
            Log("character smoothness rejected: format %d, %ux%u, %u samples (want R16G16B16A16_FLOAT %dx%d)", static_cast<int>(desc.Format), desc.Width,
                desc.Height, desc.SampleDesc.Count, width, height);
            return;
        }
        if (!CreateSharedTexture(b, desc.Width, desc.Height, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE, b.characterSmoothness11,
                                 b.characterSmoothness12, nullptr))
        {
            Log("the character smoothness copy could not be created: the materials' smoothness alone");
            b.characterSmoothness11.Reset();
            b.characterSmoothness12.Reset();
            return;
        }
        WriteSrv(b, b.characterSmoothness12.Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapCharacterSmoothness);
        b.characterSmoothnessSourceTexture = sourceTexture;
        Log("character smoothness %ux%u", desc.Width, desc.Height);
    }

    bool EnsureDepthResources(Bridge& b)
    {
        void* source;
        int width, height;
        {
            std::lock_guard<std::mutex> lock(g_depthMutex);
            source = g_depthSource;
            width = g_depthWidth;
            height = g_depthHeight;
        }
        if (source == b.depthSource && (!b.depthSourceTexture || (static_cast<UINT>(width) == b.depthWidth && static_cast<UINT>(height) == b.depthHeight &&
                                                                  (b.aoWidth == 0 || static_cast<int>(b.rtScale) == std::min(std::max(g_rtScale.load(), 2), 4)))))
            return true;
        if (b.fenceValue != 0 && !WaitForFence(b, b.fenceValue))
            return false;
        b.depth11.Reset();
        b.depth12.Reset();
        b.mask11.Reset();
        b.mask12.Reset();
        b.maskSrv.Reset();
        // the occlusion view Unity holds stays valid until shutdown (Unity may still bind it this frame)
        if (b.aoSrv)
            b.retiredAoViews.push_back(b.aoSrv);
        g_aoSrv = nullptr;
        g_aoWidth = g_aoHeight = 0;
        b.aoSrv.Reset();
        b.ao11.Reset();
        b.ao12.Reset();
        b.aoRaw12.Reset();
        b.aoHistory12[0].Reset();
        b.aoHistory12[1].Reset();
        b.roomAo12.Reset();
        b.roomAo11.Reset();
        b.roomAoSrv.Reset();
        WriteUav(b, nullptr, DXGI_FORMAT_R8G8_UNORM, HeapRoomAO);
        if (b.giSrv)
            b.retiredGiViews.push_back(b.giSrv);
        g_giSrv = nullptr;
        g_giWidth = g_giHeight = 0;
        b.giSrv.Reset();
        b.gi11.Reset();
        b.gi12.Reset();
        b.giRaw12.Reset();
        b.giHistory12[0].Reset();
        b.giHistory12[1].Reset();
        for (UINT i = 0; i < 4; i++)
            WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapGIRaw + i);
        // 0.9.1: the reflection view Unity holds stays valid until shutdown, as the indirect light's
        if (b.reflSrv)
            b.retiredReflViews.push_back(b.reflSrv);
        g_reflSrv = nullptr;
        g_reflWidth = g_reflHeight = 0;
        b.reflSrv.Reset();
        b.refl11.Reset();
        b.refl12.Reset();
        b.reflRaw12.Reset();
        b.reflHistory12[0].Reset();
        b.reflHistory12[1].Reset();
        for (UINT i = 0; i < 4; i++)
            WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapReflRaw + i);
        // 0.10.13: the air's light, as the reflections
        if (b.fogSrv)
            b.retiredReflViews.push_back(b.fogSrv);
        g_fogSrv = nullptr;
        g_fogWidth = g_fogHeight = 0;
        b.fogSrv.Reset();
        b.fog11.Reset();
        b.fog12.Reset();
        b.fogHistory12[0].Reset();
        b.fogHistory12[1].Reset();
        for (UINT i = 0; i < 3; i++)
            WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapFogHistory + i);
        // stage 2 (the skin line): the light through thin skin, as the air's light
        if (b.skinTransSrv)
            b.retiredReflViews.push_back(b.skinTransSrv);
        g_skinTransSrv = nullptr;
        g_skinTransWidth = g_skinTransHeight = 0;
        b.skinTransSrv.Reset();
        b.skinTrans11.Reset();
        b.skinTrans12.Reset();
        WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapSkinTrans);
        // 2026-12-13 (the skin line): the traced subsurface scattering, as the light through thin skin
        if (b.skinScatterSrv)
            b.retiredReflViews.push_back(b.skinScatterSrv);
        g_skinScatterSrv = nullptr;
        g_skinScatterWidth = g_skinScatterHeight = 0;
        b.skinScatterSrv.Reset();
        b.skinScatter11.Reset();
        b.skinScatter12.Reset();
        for (int i = 0; i < 2; i++)
        {
            b.skinScatterHistory11[i].Reset();
            b.skinScatterHistory12[i].Reset();
        }
        for (UINT i = 0; i < 3; i++)
            WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapSkinScatter + i);
        // 0.10.29: lights 4 - 15 direct, as the air's light
        if (b.manySrv)
            b.retiredReflViews.push_back(b.manySrv);
        g_manySrv = nullptr;
        g_manyWidth = g_manyHeight = 0;
        b.manySrv.Reset();
        b.many11.Reset();
        b.many12.Reset();
        b.manyHistory12[0].Reset();
        b.manyHistory12[1].Reset();
        for (UINT i = 0; i < 3; i++)
            WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapManyLight + i);
        b.motion12.Reset(); // 0.10.42
        WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapMotion);
        b.surfaceNormals12.Reset(); // 0.10.43
        WriteUav(b, nullptr, DXGI_FORMAT_R32_UINT, HeapSurfaceNormals);
        b.giReservoirs12[0].Reset(); // 0.10.15 (the fence above: no frame in flight uses them)
        b.giReservoirs12[1].Reset();
        b.giReservoirFrames = 0;
        b.diReservoirs12[0].Reset(); // 0.10.53
        b.diReservoirs12[1].Reset();
        b.diReservoirFrames = 0;
        b.prevValid = false;
        b.aoWidth = b.aoHeight = 0;
        WriteUav(b, nullptr, DXGI_FORMAT_R8_UNORM, HeapAORaw);
        WriteUav(b, nullptr, DXGI_FORMAT_R8_UNORM, HeapAO);
        WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapAOHistory);
        WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapAOHistory + 1);
        b.depthSourceTexture.Reset();
        b.depthSource = source; // remembered even when rejected below, so it is not checked again every frame
        b.depthWidth = b.depthHeight = 0;
        WriteUav(b, nullptr, DXGI_FORMAT_R8_UNORM, HeapMask);
        WriteSrv(b, nullptr, DXGI_FORMAT_R32_FLOAT, HeapDepth);
        // 0.8.0: the light visibility view Unity holds stays valid until shutdown, as the occlusion's
        if (b.lightMaskSrv)
            b.retiredLightMaskViews.push_back(b.lightMaskSrv);
        g_lightMaskSrv = nullptr;
        g_lightMaskWidth = g_lightMaskHeight = 0;
        b.lightMaskSrv.Reset();
        b.lightMask11.Reset();
        b.lightMask12.Reset();
        WriteUav(b, nullptr, DXGI_FORMAT_R8G8B8A8_UNORM, HeapLightMask);
        b.lightRaw12.Reset();
        b.lightHistory12[0].Reset();
        b.lightHistory12[1].Reset();
        WriteUav(b, nullptr, DXGI_FORMAT_R8G8B8A8_UNORM, HeapLightRaw);
        WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapLightHistory);
        WriteUav(b, nullptr, DXGI_FORMAT_R16G16B16A16_FLOAT, HeapLightHistory + 1);
        if (!source || width <= 0 || height <= 0)
            return true;

        // the source must be what the C# side promised: a 32-bit float texture of that size (a CopyResource needs it).
        // Unity creates RenderTextureFormat.RFloat as R32_TYPELESS (0.3.0 refused it: format 39); same copy group as R32_FLOAT
        ComPtr<ID3D11Texture2D> sourceTexture;
        if (FAILED(static_cast<ID3D11Resource*>(source)->QueryInterface(IID_PPV_ARGS(&sourceTexture))))
        {
            Log("depth source rejected: not a 2D texture");
            return true;
        }
        D3D11_TEXTURE2D_DESC desc = {};
        sourceTexture->GetDesc(&desc);
        if ((desc.Format != DXGI_FORMAT_R32_FLOAT && desc.Format != DXGI_FORMAT_R32_TYPELESS) || desc.Width != static_cast<UINT>(width) ||
            desc.Height != static_cast<UINT>(height) ||
            desc.SampleDesc.Count != 1)
        {
            Log("depth source rejected: format %d, %ux%u, %u samples (want R32_FLOAT / R32_TYPELESS %dx%d)", static_cast<int>(desc.Format), desc.Width, desc.Height,
                desc.SampleDesc.Count, width, height);
            return true;
        }
        if (!CreateSharedTexture(b, desc.Width, desc.Height, DXGI_FORMAT_R32_FLOAT, D3D11_BIND_SHADER_RESOURCE, b.depth11, b.depth12, nullptr) ||
            !CreateSharedTexture(b, desc.Width, desc.Height, DXGI_FORMAT_R8_UNORM, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS, b.mask11,
                                 b.mask12, &b.maskSrv))
            return false;
        WriteUav(b, b.mask12.Get(), DXGI_FORMAT_R8_UNORM, HeapMask);
        WriteSrv(b, b.depth12.Get(), DXGI_FORMAT_R32_FLOAT, HeapDepth);
        // 0.8.0: the main lights' visibility, same size and rows as the shadow mask
        if (!CreateSharedTexture(b, desc.Width, desc.Height, DXGI_FORMAT_R8G8B8A8_UNORM, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS,
                                 b.lightMask11, b.lightMask12, &b.lightMaskSrv))
            return false;
        WriteUav(b, b.lightMask12.Get(), DXGI_FORMAT_R8G8B8A8_UNORM, HeapLightMask);
        // 0.9.67: this frame's visibility and its history (D3D12 only); failing leaves the visibility unblended
        {
            D3D12_HEAP_PROPERTIES heap = {};
            heap.Type = D3D12_HEAP_TYPE_DEFAULT;
            D3D12_RESOURCE_DESC lightDesc = {};
            lightDesc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
            lightDesc.Width = desc.Width;
            lightDesc.Height = desc.Height;
            lightDesc.DepthOrArraySize = 1;
            lightDesc.MipLevels = 1;
            lightDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
            lightDesc.SampleDesc.Count = 1;
            lightDesc.Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
            HRESULT lightHr = b.dev12->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &lightDesc, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, nullptr,
                                                               IID_PPV_ARGS(&b.lightRaw12));
            lightDesc.Format = DXGI_FORMAT_R16G16B16A16_FLOAT;
            for (int i = 0; i < 2 && SUCCEEDED(lightHr); i++)
                lightHr = b.dev12->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &lightDesc, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, nullptr,
                                                           IID_PPV_ARGS(&b.lightHistory12[i]));
            if (SUCCEEDED(lightHr))
            {
                WriteUav(b, b.lightRaw12.Get(), DXGI_FORMAT_R8G8B8A8_UNORM, HeapLightRaw);
                WriteUav(b, b.lightHistory12[0].Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapLightHistory);
                WriteUav(b, b.lightHistory12[1].Get(), DXGI_FORMAT_R16G16B16A16_FLOAT, HeapLightHistory + 1);
            }
            else
            {
                Log("lights' visibility history could not be created (0x%08X): unblended", static_cast<unsigned>(lightHr));
                b.lightRaw12.Reset();
                b.lightHistory12[0].Reset();
                b.lightHistory12[1].Reset();
            }
        }
        g_lightMaskWidth = static_cast<int>(desc.Width);
        g_lightMaskHeight = static_cast<int>(desc.Height);
        g_lightMaskSrv = b.lightMaskSrv.Get();
        b.depthSourceTexture = sourceTexture;
        b.depthWidth = desc.Width;
        b.depthHeight = desc.Height;
        Log("depth / shadow mask %ux%u", desc.Width, desc.Height);
        CreateOcclusionTargets(b);
        return true;
    }

    void ReadCounters(Bridge& b, UINT slot)
    {
        if (!b.slotHasCounters[slot])
            return;
        b.slotHasCounters[slot] = false;
        const uint32_t* c = b.countersData + CounterCount * slot;
        // 0.7.2: the room's average indirect light (AOBlurRayGen), smoothed over frames
        if (c[7] >= 64)
        {
            const bool valid = g_bounceValid.load();
            for (int i = 0; i < 3; i++)
            {
                const float measured = static_cast<float>(c[4 + i]) / (64.0f * static_cast<float>(c[7]));
                g_bounceAverage[i] = valid ? g_bounceAverage[i].load() + (measured - g_bounceAverage[i].load()) * 0.3f : measured;
            }
            g_bounceValid = true;
        }
        // 2026-11-12: the characters' average indirect light (AOBlurRayGen's non-room texels); not valid without enough of them
        if (c[35] >= 64)
        {
            const bool valid = g_charaIndirectValid.load();
            for (int i = 0; i < 3; i++)
            {
                const float measured = static_cast<float>(c[32 + i]) / (64.0f * static_cast<float>(c[35]));
                g_charaIndirect[i] = valid ? g_charaIndirect[i].load() + (measured - g_charaIndirect[i].load()) * 0.3f : measured;
            }
            g_charaIndirectValid = true;
        }
        else
            g_charaIndirectValid = false;
        // 2026-11-12: the light around at each probe, facing the camera (floats as written; covered in the fourth)
        // 2026-11-13 (the photoreal meter swung up to 3 stops within seconds: this was taken raw, frame by frame): smoothed as the
        // averages above (0.3 a frame); a frame without a reading keeps the last value for the next ones to continue from
        for (int pi = 0; pi < 4; pi++)
        {
            float v[4];
            std::memcpy(v, c + 36 + pi * 4, sizeof(v));
            const bool ok = v[3] > 0.5f && std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]);
            if (ok)
            {
                const bool had = g_probeAroundHistory[pi].load();
                for (int i = 0; i < 3; i++)
                    g_probeAround[pi][i] = had ? g_probeAround[pi][i].load() + (v[i] - g_probeAround[pi][i].load()) * 0.3f : v[i];
                g_probeAroundHistory[pi] = true;
            }
            g_probeAroundValid[pi] = ok || g_probeAroundHistory[pi].load();
        }
        // 2026-12-15: the light of the camera's place (all around, not the way it looks) and lights 0 - 3 reaching the camera
        {
            float v[8];
            std::memcpy(v, c + 52, sizeof(v));
            const bool ok = v[3] > 0.5f && std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]);
            if (ok)
            {
                const bool had = g_placeLightValid.load();
                for (int i = 0; i < 3; i++)
                    g_placeLight[i] = had ? g_placeLight[i].load() + (v[i] - g_placeLight[i].load()) * 0.3f : v[i];
                const float most = std::isfinite(v[3]) ? std::max(v[3] - 1.0f, 0.0f) : 0.0f;
                g_placeMost = had ? g_placeMost.load() + (most - g_placeMost.load()) * 0.3f : most;
                for (int i = 0; i < 4; i++)
                {
                    const float r = std::isfinite(v[4 + i]) ? std::min(std::max(v[4 + i], 0.0f), 1.0f) : 0.0f;
                    g_placeReach[i] = had ? g_placeReach[i].load() + (r - g_placeReach[i].load()) * 0.3f : r;
                }
                g_placeLightValid = true;
            }
            g_placeLightFresh = ok;
        }
        // 0.8.7: the share of the probes on the characters that see each light (ShadowRayGen); unknown without probes
        for (int i = 0; i < 8; i++)
            g_lightReach[i] = c[3] > 0 ? static_cast<float>(c[8 + i]) / static_cast<float>(c[3]) : -1.0f;
        for (int i = 0; i < 16; i++)
            g_probeReach[i] = std::min(static_cast<float>(c[16 + i]) / 255.0f, 1.0f);
        if (b.slotCounterGeneration[slot] != g_orientationGeneration.load())
            return; // traced before the last reset: not evidence for the current camera / scene
        const unsigned topDown = g_agreeTopDown += c[0];
        const unsigned bottomUp = g_agreeBottomUp += c[1];
        g_agreeSamples += c[2];
        // decide once there is enough evidence, and change only on clear evidence
        const int current = g_bottomUp.load();
        // 0.9.94: 3 : 1, or 2 : 1 once a thousand agreements are in (a room as tall above the camera as below it)
        const unsigned total = topDown + bottomUp;
        const unsigned ratio = total >= 1000 ? 2u : 3u;
        if (total >= 100)
        {
            if (bottomUp > ratio * topDown && current != 1)
            {
                g_bottomUp = 1;
                g_lastRows = 1;
                Log("depth texture rows run bottom-up (agreements: top-down %u, bottom-up %u)", topDown, bottomUp);
            }
            else if (topDown > ratio * bottomUp && current != 0)
            {
                g_bottomUp = 0;
                g_lastRows = 0;
                Log("depth texture rows run top-down (agreements: top-down %u, bottom-up %u)", topDown, bottomUp);
            }
        }
        // keep reacting to changes (another camera, another render path): halve the history now and then
        if (topDown + bottomUp > 20000 || g_agreeSamples.load() > 40000)
        {
            g_agreeTopDown = topDown / 2;
            g_agreeBottomUp = bottomUp / 2;
            g_agreeSamples = g_agreeSamples.load() / 2;
        }
    }

    // pyramid rotation: two axes at unrelated rates, so it tumbles over the whole sphere instead of turning on one axis
    void PyramidTransform(float time, float* out)
    {
        const float a = time * 0.83f, c = time * 0.57f;
        const float ca = std::cos(a), sa = std::sin(a), cc = std::cos(c), sc = std::sin(c);
        // RotX(c) * RotY(a)
        const float r[9] = {ca, 0.0f, sa, sc * sa, cc, -sc * ca, -cc * sa, sc, cc * ca};
        for (int row = 0; row < 3; row++)
        {
            for (int column = 0; column < 3; column++)
                out[row * 4 + column] = r[row * 3 + column];
            out[row * 4 + 3] = BadgeCenter[row];
        }
    }

    // 0.9.78: the alpha copies the micromaps' bake wants on the CPU: read back to a buffer in this frame's list (the copy
    // itself is D3D11's draw, done before the D3D12 queue waits for Unity's work), mapped once the frame is done
    void RequestAlphaReadbacks(Bridge& b)
    {
        int requested = 0;
        for (auto& entry : b.alphaTextures)
        {
            AlphaTexture& copy = entry.second;
            if (!copy.wantCpu || copy.cpu || copy.readback || copy.failed || !copy.texture12)
                continue;
            if (++requested > 16)
                break;
            const D3D12_RESOURCE_DESC desc = copy.texture12->GetDesc();
            UINT rows = 0;
            UINT64 rowBytes = 0, total = 0;
            b.dev12->GetCopyableFootprints(&desc, 0, 1, 0, &copy.readbackFootprint, &rows, &rowBytes, &total);
            if (total == 0 || !CreateBuffer(b.dev12.Get(), total, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST, copy.readback))
            {
                copy.wantCpu = false;
                continue;
            }
            D3D12_RESOURCE_BARRIER toCopy = Transition(copy.texture12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_COPY_SOURCE);
            b.list->ResourceBarrier(1, &toCopy);
            D3D12_TEXTURE_COPY_LOCATION destination = {};
            destination.pResource = copy.readback.Get();
            destination.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
            destination.PlacedFootprint = copy.readbackFootprint;
            D3D12_TEXTURE_COPY_LOCATION from = {};
            from.pResource = copy.texture12.Get();
            from.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
            from.SubresourceIndex = 0;
            b.list->CopyTextureRegion(&destination, 0, 0, 0, &from, nullptr);
            D3D12_RESOURCE_BARRIER back = Transition(copy.texture12.Get(), D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_COMMON);
            b.list->ResourceBarrier(1, &back);
            b.ommReadbacks.push_back(entry.first);
        }
    }

    void CompleteAlphaReadbacks(Bridge& b)
    {
        const UINT64 completed = b.fence12->GetCompletedValue();
        for (auto& entry : b.alphaTextures)
        {
            AlphaTexture& copy = entry.second;
            if (!copy.readback || copy.readbackFence == 0 || completed < copy.readbackFence)
                continue;
            const D3D12_SUBRESOURCE_FOOTPRINT& f = copy.readbackFootprint.Footprint;
            auto raw = std::make_shared<omm::RawAlpha>();
            raw->width = f.Width;
            raw->height = f.Height;
            raw->texels.resize(static_cast<size_t>(f.Width) * f.Height);
            void* mapped = nullptr;
            const D3D12_RANGE all = {0, static_cast<SIZE_T>(copy.readbackFootprint.Offset + static_cast<UINT64>(f.RowPitch) * f.Height)};
            if (SUCCEEDED(copy.readback->Map(0, &all, &mapped)) && mapped)
            {
                const uint8_t* bytes = static_cast<const uint8_t*>(mapped) + copy.readbackFootprint.Offset;
                for (UINT y = 0; y < f.Height; y++)
                    memcpy(raw->texels.data() + static_cast<size_t>(y) * f.Width, bytes + static_cast<size_t>(y) * f.RowPitch, f.Width);
                const D3D12_RANGE none = {0, 0};
                copy.readback->Unmap(0, &none);
                copy.cpu = raw;
            }
            else
                copy.wantCpu = false;
            copy.readback.Reset(); // the frame that wrote it is done
            copy.readbackFence = 0;
        }
    }

    // 0.9.78: the micromaps the worker finished: each mesh's array built (before the bottom levels that link to them: a UAV
    // barrier follows), its index buffer and descriptions uploaded
    std::atomic<int> g_ommMeshes{0};
    std::atomic<long long> g_ommBytes{0};

    void BuildOmmArrays(Bridge& b)
    {
        if (!b.baker)
            return;
        std::vector<omm::BakeResult> results;
        b.baker->TakeResults(results);
        if (results.empty())
            return;
        int built = 0;
        uint64_t triangles = 0, transparent = 0, opaque = 0, unknown = 0, mixed = 0, micromaps = 0, bytes = 0;
        uint64_t microT = 0, microO = 0, microU = 0;
        double ms = 0.0;
        for (omm::BakeResult& r : results)
        {
            auto it = b.omms.find(r.meshId);
            if (it == b.omms.end() || it->second.pendingKey != r.key || r.key == 0)
                continue; // superseded, or the mesh is gone
            GpuOmm& omm = it->second;
            omm.pendingKey = 0;
            Discard(b, omm.array);
            Discard(b, omm.scratch);
            Discard(b, omm.input);
            Discard(b, omm.descs);
            Discard(b, omm.indices);
            omm.key = 0;
            omm.surfaceUsed.clear();
            if (r.indices.empty())
                continue;
            const size_t indexBytes = r.indices.size() * sizeof(int32_t);
            if (!CreateUploadBuffer(b.dev12.Get(), indexBytes, omm.indices) || !WriteUpload(omm.indices.Get(), r.indices.data(), indexBytes))
                continue;
            if (!r.descs.empty())
            {
                static_assert(sizeof(D3D12_RAYTRACING_OPACITY_MICROMAP_DESC) == 8, "a micromap description is 8 bytes on the GPU");
                const size_t inputBytes = std::max<size_t>(Align(r.data.size(), 128), 128);
                const size_t descBytes = r.descs.size() * sizeof(D3D12_RAYTRACING_OPACITY_MICROMAP_DESC);
                r.data.resize(inputBytes, 0);
                if (!CreateUploadBuffer(b.dev12.Get(), inputBytes, omm.input) || !WriteUpload(omm.input.Get(), r.data.data(), inputBytes) ||
                    !CreateUploadBuffer(b.dev12.Get(), descBytes, omm.descs) || !WriteUpload(omm.descs.Get(), r.descs.data(), descBytes))
                {
                    Discard(b, omm.indices);
                    continue;
                }
                D3D12_RAYTRACING_OPACITY_MICROMAP_ARRAY_DESC arrayDesc = {};
                arrayDesc.NumOmmHistogramEntries = static_cast<UINT>(r.histogram.size());
                arrayDesc.pOmmHistogram = r.histogram.data();
                arrayDesc.InputBuffer = omm.input->GetGPUVirtualAddress();
                arrayDesc.PerOmmDescs.StartAddress = omm.descs->GetGPUVirtualAddress();
                arrayDesc.PerOmmDescs.StrideInBytes = sizeof(D3D12_RAYTRACING_OPACITY_MICROMAP_DESC);
                D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS inputs = {};
                inputs.Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_OPACITY_MICROMAP_ARRAY;
                inputs.Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE;
                inputs.NumDescs = 1;
                inputs.DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY;
                inputs.pOpacityMicromapArrayDesc = &arrayDesc;
                D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO info = {};
                b.dev12->GetRaytracingAccelerationStructurePrebuildInfo(&inputs, &info);
                if (info.ResultDataMaxSizeInBytes == 0 ||
                    !CreateUavBuffer(b.dev12.Get(), Align(info.ResultDataMaxSizeInBytes, AsAlignment), D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE, omm.array) ||
                    !CreateUavBuffer(b.dev12.Get(), Align(std::max<UINT64>(info.ScratchDataSizeInBytes, 1), AsAlignment), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, omm.scratch))
                {
                    Discard(b, omm.indices);
                    Discard(b, omm.input);
                    Discard(b, omm.descs);
                    Discard(b, omm.array);
                    continue;
                }
                D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC build = {};
                build.DestAccelerationStructureData = omm.array->GetGPUVirtualAddress();
                build.Inputs = inputs;
                build.ScratchAccelerationStructureData = omm.scratch->GetGPUVirtualAddress();
                b.list->BuildRaytracingAccelerationStructure(&build, 0, nullptr);
                bytes += info.ResultDataMaxSizeInBytes;
            }
            omm.key = r.key;
            omm.surfaceUsed = r.surfaceUsed;
            built++;
            triangles += r.triangles;
            transparent += r.transparent;
            opaque += r.opaque;
            unknown += r.unknown;
            mixed += r.mixed;
            micromaps += r.descs.size();
            microT += r.microTransparent;
            microO += r.microOpaque;
            microU += r.microUnknown;
            ms += r.ms;
        }
        if (built > 0)
        {
            D3D12_RESOURCE_BARRIER barrier = GlobalUavBarrier();
            b.list->ResourceBarrier(1, &barrier);
            int meshes = 0;
            for (const auto& entry : b.omms)
                if (entry.second.key != 0)
                    meshes++;
            g_ommMeshes = meshes;
            g_ommBytes += static_cast<long long>(bytes);
            const double micro = static_cast<double>(std::max<uint64_t>(microT + microO + microU, 1));
            Log("opacity micromaps: %d meshes (%llu cut-out triangles: %llu see-through, %llu solid, %llu unknown, %llu mixed -> %llu micromaps, "
                "%llu KB); micro-triangles %.0f%% see-through %.0f%% solid %.0f%% to the any-hit shader; bake %.0f ms on the workers (side by side); %d meshes "
                "with micromaps, %zu bakes queued",
                built, static_cast<unsigned long long>(triangles), static_cast<unsigned long long>(transparent), static_cast<unsigned long long>(opaque),
                static_cast<unsigned long long>(unknown), static_cast<unsigned long long>(mixed), static_cast<unsigned long long>(micromaps),
                static_cast<unsigned long long>(bytes / 1024), 100.0 * microT / micro, 100.0 * microO / micro, 100.0 * microU / micro, ms, meshes,
                b.baker->Queued());
        }
    }

    // 2026-12-12: the last frames' top levels, for the device-loss log (all of them: HangDump.h)
    void LogTlasFrames()
    {
        for (UINT k = 0; k < 4 && k < g_frameNoteCount; k++)
        {
            const FrameNote& f = g_frameNotes[(g_frameNoteCount - 1 - k) % FrameNotes];
            Log("top level of frame %u: %s, %u instances (%u of the scene), %d bottom levels built in it, %d meshes put off, camera (%.2f, %.2f, %.2f)", f.frame,
                f.sceneMode ? "the scene" : f.triangle ? "no scene (the test triangle)" : "no scene (the badge alone)", f.instances, f.sceneInstances, f.builds,
                f.deferredMeshes, f.camera[0], f.camera[1], f.camera[2]);
        }
    }

    struct FrameWork
    {
        const Snapshot* snapshot = nullptr; // null: preview / badge only, from the current scene
        bool shadows = false;               // trace the shadow mask (a camera frame with the depth copy)
        int frame = -1;
    };

    bool RunFrame(Bridge& b, const Snapshot& scene, const FrameWork& work)
    {
        const UINT slot = b.frameIndex % FrameSlots;
        // this slot's allocator, constants, instance buffer, counters and timestamps were used FrameSlots frames ago
        StageMark("frame start");
        if (b.slotFence[slot] != 0 && !WaitForFence(b, b.slotFence[slot]))
            return false;
        StageMark("slot fence");
        CollectGarbage(b);
        StageMark("garbage");
        ReadCounters(b, slot);
        StageMark("counters");
        CompleteAlphaReadbacks(b); // 0.9.78
        // 0.10.71: the first normals the workers finished since the last frame; this frame's budget for new work
        if (b.normals)
        {
            b.normals->TakeResults(b.readyNormals);
            g_normalsQueued = static_cast<int>(b.normals->Queued());
        }
        NewWorkBudget budget;
        budget.limitMs = g_newWorkBudgetMs.load();
        if (b.slotHasTiming[slot] && b.timestampFrequency != 0)
        {
            const UINT64* t = b.timestampData + TimestampsPerSlot * slot;
            const double toMs = 1000.0 / static_cast<double>(b.timestampFrequency);
            if (t[1] >= t[0])
                g_buildMs = static_cast<float>(static_cast<double>(t[1] - t[0]) * toMs);
            if (t[9] >= t[1])
                g_gpuMs = static_cast<float>(static_cast<double>(t[9] - t[1]) * toMs);
            for (UINT i = 0; i < 8; i++)
                if (t[i + 2] >= t[i + 1])
                    g_passMs[i] = static_cast<float>(static_cast<double>(t[i + 2] - t[i + 1]) * toMs);
            // 0.10.67: every step on its own (stamp 5 -> 6 split by 10, 11 and 12); 0.10.68: 0 -> 1 split by 13 (builds, liquid)
            const UINT from[StepCount] = {0, 13, 1, 2, 3, 4, 5, 10, 11, 12, 6, 7, 8};
            const UINT to[StepCount] = {13, 1, 2, 3, 4, 5, 10, 11, 12, 6, 7, 8, 9};
            for (int i = 0; i < StepCount; i++)
                g_stepMs[i] = t[to[i]] >= t[from[i]] ? static_cast<float>(static_cast<double>(t[to[i]] - t[from[i]]) * toMs) : -1.0f;
        }
        UpdateLedger(b); // 0.10.67: at most every two seconds

        const bool shadows = work.shadows && b.depth12 && b.mask12 && b.depthSourceTexture && scene.camera.valid;
        bool probesOn = false; // 0.9.2
        {
            std::lock_guard<std::mutex> lock(g_sceneMutex);
            probesOn = g_probesOn && g_unified;
        }
        // 0.6.0: occlusion with the shadow mask, from the same depth and scene. 2026-11-10: "occlusion" is the half-size steps
        // as a whole (the occlusion's step makes the motion and normals the others read): they run while any of them is
        // wanted - the occlusion, the indirect light, the reflections, the air, lights 4 - 15, the light through skin, the
        // reference path tracer. Before, turning the occlusion off turned all of them off; now its rays alone stop
        // (aoParams[1] < 0: AORayGen gives 1).
        bool halfWanted;
        {
            std::lock_guard<std::mutex> lock(g_sceneMutex);
            halfWanted = g_aoEnabled.load() || g_giEnabled || g_reflEnabled.load() || g_fogParams[0] > 0.5f || g_emitterParams[3] > 0.5f ||
                         g_skinParams[0] > 0.5f || g_skinScatter[0] > 0.5f || g_perfParams[2] > 0.5f;
        }
        const bool occlusion = shadows && halfWanted && b.ao12 && b.aoRaw12 && b.aoHistory12[0] && b.aoHistory12[1] && b.roomAo12;
        if (shadows)
            b.ctx11->CopyResource(b.depth11.Get(), b.depthSourceTexture.Get());
        if (shadows && b.characterSmoothness11 && b.characterSmoothnessSourceTexture) // stage 2 (the skin line)
            b.ctx11->CopyResource(b.characterSmoothness11.Get(), b.characterSmoothnessSourceTexture.Get());
        // the materials of this scene, and the alpha copies of new cut-out textures (D3D11 draws, before the signal)
        const double copiesStarted = NowMs(); // 0.10.71
        std::unordered_map<int, SceneMaterial> materials;
        GatherMaterials(scene, materials);
        EnsureAlphaTextures(b, materials, budget);
        // 0.6.6: colour copies of the room's materials, copies of the lightmaps the room's meshes use (D3D11 draws, before
        // the signal like the alpha copies)
        for (const auto& entry : materials)
        {
            if (entry.second.color && entry.second.texture)
                EnsureCopy(b, b.colorTextures, entry.second.textureKey, entry.second.texture.Get(), 0, nullptr, nullptr, nullptr, &budget);
            // 0.8.8: the glow maps
            if (entry.second.hasEmission && entry.second.emissionSource)
                EnsureCopy(b, b.colorTextures, entry.second.emissionKey, entry.second.emissionSource.Get(), 0, nullptr, nullptr, nullptr, &budget);
            // 0.8.6: the characters' colours (main texture times the colour mask's blend)
            if (entry.second.characterColor && entry.second.colorSource)
                EnsureCopy(b, b.colorTextures, entry.second.colorKey, entry.second.colorSource.Get(), 3, nullptr, entry.second.colorMask.Get(),
                           entry.second.colorParams, &budget);
        }
        std::unordered_map<int, UINT> lightmapSlots;
        {
            std::unordered_map<int, SceneLightmap> lightmaps;
            {
                std::lock_guard<std::mutex> lock(g_sceneMutex);
                for (const auto& entry : scene.meshes)
                    if (entry.second.lightmap >= 0 && lightmaps.count(entry.second.lightmap) == 0)
                    {
                        auto it = g_lightmaps.find(entry.second.lightmap);
                        if (it != g_lightmaps.end())
                            lightmaps.emplace(entry.second.lightmap, it->second);
                    }
            }
            for (const auto& entry : lightmaps)
            {
                const AlphaTexture* copy = EnsureCopy(b, b.lightmapTextures, entry.second.key, entry.second.texture.Get(),
                                                      entry.second.encoding == 1 ? 2 : 1, entry.second.decode, nullptr, nullptr, &budget);
                if (copy)
                    lightmapSlots.emplace(entry.first, copy->slot);
            }
        }
        g_partNow[PartCopies] += NowMs() - copiesStarted;
        StageMark("texture copies");

        // D3D11 -> D3D12: everything Unity queued so far (the depth copy, last frame's reads of our textures) comes first
        const UINT64 unityDone = ++b.fenceValue;
        CHECK(b.ctx11->Signal(b.fence11.Get(), unityDone));
        b.ctx11->Flush();
        CHECK(b.queue->Wait(b.fence12.Get(), unityDone));
        StageMark("unity flush");

        CHECK(b.allocators[slot]->Reset());
        CHECK(b.list->Reset(b.allocators[slot].Get(), nullptr));
        KeepPassOrder(); // 2026-11-13: this frame's dispatch order starts empty, the last ones kept, for a device loss post-mortem
        const UINT stampBase = TimestampsPerSlot * slot;
        b.list->EndQuery(b.timestamps.Get(), D3D12_QUERY_TYPE_TIMESTAMP, stampBase);
        UpscaleRecordPending(b, b.list.Get()); // 2026-11-11: a frame late, the frame before's upscale first (its own state)

        // 0.9.78: the alpha copies the micromaps' bake waits for, and the micromaps baked since the last frame
        if (b.ommSupported)
        {
            RequestAlphaReadbacks(b);
            StageMark("alpha readbacks");
            BuildOmmArrays(b);
            StageMark("micromaps");
        }

        // 0.9.0: the GPU-skinned meshes posed for this frame
        g_statSkinned = 0;
        g_statRefits = 0;
        const double skinningStarted = NowMs(); // 0.10.71
        g_traceMarks.clear(); // 2026-12-12: the list's first mark
        MarkTrace(b, "skinning and bottom levels");
        if (!SkinMeshes(b, slot, scene, budget))
            return false;
        g_partNow[PartSkinning] += NowMs() - skinningStarted;
        StageMark("skinning");

        // the scene: build what changed, collect the instances
        std::vector<int> instanceIds; // 2026-12-12: each scene instance's mesh id (the test triangle and the badge: none)
        std::vector<D3D12_RAYTRACING_INSTANCE_DESC> instances;
        const bool foliageLod = g_foliageLod.load(); // 2026-11-11
        const float foliageLodDistance = g_foliageLodDistance.load();
        int lodFar = 0, lodNear = 0;
        instances.reserve(scene.meshes.size() + 2);
        std::vector<int> thinMeshes; // 0.10.77: the meshes taken as see-through cards this frame (RTB_GetThinMeshes)
        std::unordered_set<int> instancedNow; // 2026-11-12: this frame's instances (the ones new to it go to g_entered)
        // one record per geometry; an instance's InstanceID is where its records start
        std::vector<GeometryRecord> records;
        records.reserve(scene.meshes.size() * 2 + 1);
        std::vector<liquid::RecordOwner> recordOwners; // the liquid line: per record its mesh and material (parts: none)
        recordOwners.reserve(scene.meshes.size() * 2 + 1);
        std::vector<EmitterRangeCpu> emitterCandidates; // 0.10.21
        std::vector<ResolvedSurface> surfaces;
        std::vector<std::pair<uint32_t, const std::vector<float>*>> partsPending; // 0.9.45: records whose material has parts
        std::vector<ID3D12Resource*> cutOutTextures; // the alpha copies this frame reads (state transitions)
        std::unordered_set<uint32_t> cutOutSlots;
        int builds = 0, triangles = 0, cutOutSurfaces = 0;
        int normalStats[4] = {};
        std::vector<int> missingNormals;
        int normalReasons[7] = {};
        int normalReasonIds[7][4] = {}, normalReasonIdCount[7] = {}; // no allocation per frame (the review)
        // 0.10.71: a texture slot's copy (alpha, colour, glow or lightmap: all share the slots), for the state transitions
        // below; was a walk over every copy for each slot a frame reads
        std::unordered_map<uint32_t, ID3D12Resource*> slotTextures;
        slotTextures.reserve(b.alphaTextures.size() + b.colorTextures.size() + b.lightmapTextures.size());
        for (const auto* copies : {&b.alphaTextures, &b.colorTextures, &b.lightmapTextures})
            for (const auto& copy : *copies)
                if (copy.second.slot != NoSlot && copy.second.texture12)
                    slotTextures.emplace(copy.second.slot, copy.second.texture12.Get());
        for (const auto& entry : scene.meshes)
        {
            bool usable = false;
            // 0.10.71: a mesh never built is new work: within the budget, else a later frame (it is left out until then)
            const bool fresh = !b.meshes[entry.first].built;
            if (fresh && !budget.Allow())
            {
                budget.deferredMeshes++;
                continue;
            }
            const double meshStarted = NowMs();
            if (!UpdateMesh(b, slot, entry.first, entry.second, materials, lightmapSlots, surfaces, usable, builds, budget))
                return false;
            const double meshMs = NowMs() - meshStarted;
            g_partNow[PartMeshes] += meshMs;
            if (fresh)
            {
                budget.spentMs += meshMs;
                if (b.meshes[entry.first].built)
                    budget.done++;
            }
            if (!usable)
                continue;
            const GpuMesh& mesh = b.meshes[entry.first];
            {
                const bool roomMesh = IsRoomMask(entry.second.mask);
                const bool withNormals = mesh.hasPositions && mesh.descriptorSlot != NoSlot;
                normalStats[(roomMesh ? 0 : 2) + (withNormals ? 0 : 1)]++;
                if (!withNormals && missingNormals.size() < 256)
                    missingNormals.push_back(entry.first);
                // 2026-11-14 (the skin line: after the 11-13 fixes most hair and accessories in an H room still had none, "16 of
                // 45"; the normals' way had no log at all): why each one is without, counted by reason and logged on change
                if (!withNormals)
                {
                    int reason;
                    if (mesh.descriptorSlot == NoSlot)
                        reason = 0; // no descriptor slot (the heap's mesh slots used up?)
                    else if (entry.second.skin)
                        reason = !mesh.skinReady ? 1 : !mesh.skinOut ? 2 : mesh.normalsAsked ? 3 : 4;
                    else
                        reason = mesh.normalsAsked ? 5 : 6;
                    normalReasons[reason]++;
                    if (normalReasonIdCount[reason] < 4)
                        normalReasonIds[reason][normalReasonIdCount[reason]++] = entry.first;
                }
            }
            // 2026-11-12 (the studio's GPU hangs): an instance's transform must be finite and invertible - a ray is carried into
            // the mesh's own space by its inverse; a part scaled to 0 (the studio hides items and accessories that way, and
            // places what it loads before giving it its scale) or a NaN from a solver turns that ray into infinities, and the
            // traversal never ends. Such an instance is left out this frame (as an unusable one), counted in the log
            if (!entry.second.skin)
            {
                const float* t = entry.second.transform;
                bool finite = true;
                for (int k = 0; k < 12 && finite; k++)
                    finite = std::isfinite(t[k]) && std::fabs(t[k]) < 1.0e7f;
                const double det = finite ? static_cast<double>(t[0]) * (static_cast<double>(t[5]) * t[10] - static_cast<double>(t[6]) * t[9]) -
                                                static_cast<double>(t[1]) * (static_cast<double>(t[4]) * t[10] - static_cast<double>(t[6]) * t[8]) +
                                                static_cast<double>(t[2]) * (static_cast<double>(t[4]) * t[9] - static_cast<double>(t[5]) * t[8])
                                          : 0.0;
                if (!finite || !(std::fabs(det) > 1.0e-12))
                {
                    g_badTransforms++;
                    continue;
                }
            }
            D3D12_RAYTRACING_INSTANCE_DESC instance = {};
            // 0.9.0: a GPU-skinned mesh is posed in world space
            static const float worldSpace[12] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0};
            WriteTransform(instance, entry.second.skin ? worldSpace : entry.second.transform);
            instance.InstanceID = static_cast<UINT>(records.size()) & 0xFFFFFFu;
            instance.InstanceMask = entry.second.mask;
            // 0.10.77: the body's clothing mask (Koikatsu cuts the skin under clothes with _AlphaMask) is no see-through card:
            // with it the whole body counted as thin, left out of the occlusion, the indirect light and the liquid (a
            // live test: the liquid never met the heroine, the bot's run did; reported by the skin line)
            // 0.10.78: only while the plugin asks for it (RTB_SetThinCards; off by default). "Every submesh has an alpha copy"
            // says nothing of how see-through it is: whole outfits drawn with alpha-variant shaders (a mod dress, a swimsuit,
            // shoes, 22 of 73 character materials in one bot run) were left out of the occlusion, the indirect light and the
            // liquid (the skin line, RT2 renders\20261103_174710: the liquid went through her dress onto the skin). Off, every
            // character mesh stays solid where its texture is (the occlusion's and indirect light's rays test the texel where
            // they hit and go on through a gap, HitInGap; hair lets them on by its share)
            if (g_thinCards.load() && entry.second.mask == MaskScene && !surfaces.empty() &&
                std::all_of(surfaces.begin(), surfaces.end(), [](const ResolvedSurface& s) { return s.texture != NoTexture && s.alphaSource != 1; }))
            {
                instance.InstanceMask = MaskSceneThin;
                if (thinMeshes.size() < 512)
                    thinMeshes.push_back(entry.first);
            }
            // 2026-11-11 (the foliage LOD): cut-out room geometry with micromaps, all of it farther than the LOD distance (its
            // bounding sphere through its transform): its micromaps decide alone (forced 2-state), no any-hit shader
            if (foliageLod && mesh.builtOmmKey != 0 && IsRoomMask(entry.second.mask) && !entry.second.skin && mesh.boundsVertexVersion != ~0ull)
            {
                const float* t = entry.second.transform;
                float centre[3];
                for (int r = 0; r < 3; r++)
                    centre[r] = t[r * 4] * mesh.boundsCentre[0] + t[r * 4 + 1] * mesh.boundsCentre[1] + t[r * 4 + 2] * mesh.boundsCentre[2] + t[r * 4 + 3];
                float scale = 0.0f;
                for (int c = 0; c < 3; c++)
                    scale = std::max(scale, std::sqrt(t[c] * t[c] + t[4 + c] * t[4 + c] + t[8 + c] * t[8 + c]));
                const float dx = centre[0] - scene.camera.position[0], dy = centre[1] - scene.camera.position[1], dz = centre[2] - scene.camera.position[2];
                const float nearest = std::sqrt(dx * dx + dy * dy + dz * dz) - mesh.boundsRadius * scale;
                if (nearest > foliageLodDistance)
                {
                    instance.Flags |= D3D12_RAYTRACING_INSTANCE_FLAG_FORCE_OMM_2_STATE;
                    lodFar++;
                }
                else
                    lodNear++;
            }
            instance.AccelerationStructure = mesh.blas->GetGPUVirtualAddress();
            instances.push_back(instance);
            instanceIds.push_back(entry.first); // 2026-12-12: for the device-loss log
            // 2026-11-12: a mesh entering the top level this frame (it was not in the last one)
            instancedNow.insert(entry.first);
            if (g_instancedBefore.count(entry.first) == 0)
            {
                uint32_t flags = (IsRoomMask(entry.second.mask) ? 1u : 0u) | (entry.second.skin ? 2u : 0u) | (mesh.builtOmmKey != 0 ? 16u : 0u);
                for (const ResolvedSurface& s : surfaces)
                    flags |= (s.texture != NoTexture ? 4u : 0u) | (s.transmission > 0.0f ? 8u : 0u);
                std::lock_guard<std::mutex> lock(g_enteredMutex);
                g_entered.push_back({entry.first, mesh.indexCount / 3, flags, b.frameIndex});
                if (g_entered.size() > 256)
                    g_entered.erase(g_entered.begin(), g_entered.begin() + static_cast<std::ptrdiff_t>(g_entered.size() - 256));
            }
            triangles += static_cast<int>(mesh.indexCount / 3);
            // 0.10.42: where it was last frame: its transform then (a skinned mesh is posed in world space: the identity) and
            // whether MeshPrevPositions holds its vertices then (characters only: the room stays where it is)
            const float* thenTransform = entry.second.skin ? worldSpace : mesh.hasLastTransform ? mesh.lastTransform : entry.second.transform;
            const bool prevKnown = !IsRoomMask(entry.second.mask) && mesh.hasPositions && mesh.descriptorSlot != NoSlot && mesh.slotPrevVersion != 0 &&
                                   (entry.second.skin ? mesh.skinPrevValid : (mesh.prevPositionUpload && mesh.hasLastTransform));
            for (const ResolvedSurface& s : surfaces)
            {
                // 0.10.21: a glowing piece of a room mesh with positions: a candidate light
                if (IsRoomMask(entry.second.mask) && !entry.second.skin && mesh.hasPositions && mesh.descriptorSlot != NoSlot && s.indexCount >= 3 &&
                    (s.emission[0] > 0.0f || s.emission[1] > 0.0f || s.emission[2] > 0.0f))
                {
                    EmitterRangeCpu e = {};
                    memcpy(e.rows, entry.second.transform, sizeof(e.rows));
                    e.record = static_cast<uint32_t>(records.size());
                    e.meshSlot = mesh.descriptorSlot;
                    e.firstIndex = s.firstIndex;
                    e.triangles = s.indexCount / 3;
                    emitterCandidates.push_back(e);
                }
                GeometryRecord record = {};
                record.texture = s.texture;
                record.meshSlot = mesh.descriptorSlot;
                record.firstIndex = s.firstIndex;
                record.cutoff = s.cutoff;
                record.alphaScale = s.alphaScale;
                record.colorTexture = s.colorTexture;
                record.lightmap = s.lightmap;
                record.kind = s.kind;
                memcpy(record.st, s.st, sizeof(record.st));
                memcpy(record.tint, s.tint, sizeof(record.tint));
                memcpy(record.lightmapST, s.lightmapST, sizeof(record.lightmapST));
                record.emissionTexture = s.emissionTexture;
                memcpy(record.emission, s.emission, sizeof(record.emission));
                record.glowLightShare = s.glowLightShare; // 2026-12-13
                record.smoothness = s.smoothness;
                record.metallic = s.metallic;
                record.transmission = s.transmission;
                memcpy(record.prevRows, thenTransform, sizeof(record.prevRows)); // 0.10.42
                memcpy(record.nowRows, entry.second.skin ? worldSpace : entry.second.transform, sizeof(record.nowRows)); // 0.10.48
                // only where this frame's slot holds its positions (kind bit 2): a mesh without UVs keeps a stale slot, whose
                // index buffer may be gone (BridgeTest 4: reading it hung the GPU)
                if (prevKnown && (s.kind & 4u) != 0u)
                    record.kind |= 16u;
                if (s.parts)
                    partsPending.emplace_back(static_cast<uint32_t>(records.size()), s.parts);
                records.push_back(record);
                {
                    liquid::RecordOwner owner;
                    owner.mesh = entry.first;
                    owner.material = s.material;
                    owner.slot = record.meshSlot;
                    owner.kind = record.kind;
                    owner.room = IsRoomMask(entry.second.mask);
                    // P1 (the wetness atlas): its triangles for its area, the transform's area scale, its uv1
                    owner.vertices = entry.second.vertices.get();
                    owner.indices = entry.second.indices.get();
                    if (!entry.second.skin)
                    {
                        const float* m = entry.second.transform;
                        const float sx = std::sqrt(m[0] * m[0] + m[4] * m[4] + m[8] * m[8]), sy = std::sqrt(m[1] * m[1] + m[5] * m[5] + m[9] * m[9]),
                                    sz = std::sqrt(m[2] * m[2] + m[6] * m[6] + m[10] * m[10]);
                        owner.areaScale = std::pow(std::max(sx * sy * sz, 1e-12f), 2.0f / 3.0f);
                    }
                    owner.uv1 = (record.kind & 2u) != 0u;
                    recordOwners.push_back(owner);
                }
                // 0.6.6: the colour and lightmap copies this frame reads (state transitions, like the alpha copies)
                for (uint32_t shadedSlot : {s.colorTexture, s.lightmap, s.emissionTexture})
                    if (shadedSlot != NoTexture && cutOutSlots.insert(shadedSlot).second)
                    {
                        auto found = slotTextures.find(shadedSlot);
                        if (found != slotTextures.end())
                            cutOutTextures.push_back(found->second);
                    }
                if (s.texture == NoTexture)
                    continue;
                cutOutSurfaces++;
                if (cutOutSlots.insert(s.texture).second)
                {
                    auto found = slotTextures.find(s.texture);
                    if (found != slotTextures.end())
                        cutOutTextures.push_back(found->second);
                }
            }
            // 0.10.42: this frame's transform is the next one's last
            GpuMesh& moved = b.meshes[entry.first];
            memcpy(moved.lastTransform, entry.second.transform, sizeof(moved.lastTransform));
            moved.hasLastTransform = true;
        }
        g_statAlphaSurfaces = cutOutSurfaces;
        {
            std::lock_guard<std::mutex> lock(g_thinMutex);
            g_thinMeshes = std::move(thinMeshes);
        }
        g_instancedBefore.swap(instancedNow); // 2026-11-12
        g_deferredMeshes = budget.deferredMeshes; // 0.10.71
        g_deferredCopies = budget.deferredCopies;
        {
            // 2026-11-12: the instances left out for their transforms, logged when the count moves (at most every 2 s)
            static uint64_t badLogged = 0, implausibleLogged = 0;
            static double badLoggedAt = 0.0;
            const uint64_t bad = g_badTransforms.load(), implausible = g_gpuReadsImplausible.load();
            if ((bad != badLogged || implausible != implausibleLogged) && NowMs() - badLoggedAt > 2000.0)
            {
                Log("left out of the trees so far: %llu instances for a transform not finite or not invertible (scaled to 0, NaN); "
                    "%llu meshes read from the GPU with positions that were no mesh (read again later)",
                    static_cast<unsigned long long>(bad), static_cast<unsigned long long>(implausible));
                badLogged = bad;
                implausibleLogged = implausible;
                badLoggedAt = NowMs();
            }
        }
        {
            std::lock_guard<std::mutex> lock(g_normalMutex);
            std::copy(std::begin(normalStats), std::end(normalStats), g_normalStats);
            g_missingNormals = std::move(missingNormals);
        }
        {
            // 2026-11-14: the reasons behind the meshes without normals (above), logged when they change, at most every 5 s
            // (the review: built only when it may be logged - every 5 s and on a change of the counts - not every frame)
            static int lastReasons[7] = {};
            static double lastReasonsAt = -1e9;
            static const char* names[7] = {"no descriptor slot", "skinned, not skinned yet", "skinned, no output buffer",
                                           "skinned without normals, asked", "skinned without normals, not asked",
                                           "posed on the CPU, asked", "posed on the CPU, not asked"};
            if (NowMs() - lastReasonsAt > 5000.0 && !std::equal(std::begin(normalReasons), std::end(normalReasons), std::begin(lastReasons)))
            {
                std::copy(std::begin(normalReasons), std::end(normalReasons), std::begin(lastReasons));
                lastReasonsAt = NowMs();
                std::string text;
                for (int r = 0; r < 7; r++)
                {
                    if (!normalReasons[r])
                        continue;
                    char part[160];
                    snprintf(part, sizeof(part), "%s%s %d (", text.empty() ? "" : "; ", names[r], normalReasons[r]);
                    text += part;
                    for (int i = 0; i < normalReasonIdCount[r]; i++)
                        text += (i ? " " : "") + std::to_string(normalReasonIds[r][i]);
                    text += ")";
                }
                if (!text.empty())
                    Log("RT normals: without, by reason: %s; normal workers' queue %zu, results waiting %zu", text.c_str(),
                        b.normals ? b.normals->Queued() : static_cast<size_t>(0), b.readyNormals.size());
            }
            // 2026-11-14: the mesh slots - free, waiting for the GPU, and the rewrites since the last line by reason
            static double lastSlotsAt = -1e9;
            if (NowMs() - lastSlotsAt > 5000.0)
            {
                lastSlotsAt = NowMs();
                size_t waitingMesh = 0;
                for (const auto& s : b.slotGarbage)
                    waitingMesh += s.second.first ? 0 : 1;
                for (const auto& s : b.pendingSlots)
                    waitingMesh += s.first ? 0 : 1;
                int holding = 0;
                for (const auto& m : b.meshes)
                    holding += m.second.descriptorSlot != NoSlot ? 1 : 0;
                Log("mesh slots: free %zu of %u, waiting for the GPU %zu, held by meshes %d of %zu; rewrites since the last line - "
                    "CPU-posed: no slot %lld, indices %lld, uvs %lld, uv1 %lld, positions %lld, has positions %lld, last positions %lld; "
                    "skinned: no slot %lld, indices %lld, uvs %lld, uv1 %lld, positions %lld, has positions %lld, last positions %lld",
                    b.freeMeshSlots.size(), MaxMeshSlots, waitingMesh, holding, b.meshes.size(), g_slotRewrites[0], g_slotRewrites[1],
                    g_slotRewrites[2], g_slotRewrites[3], g_slotRewrites[4], g_slotRewrites[5], g_slotRewrites[6], g_slotRewrites[7],
                    g_slotRewrites[8], g_slotRewrites[9], g_slotRewrites[10], g_slotRewrites[11], g_slotRewrites[12], g_slotRewrites[13]);
                std::fill(std::begin(g_slotRewrites), std::end(g_slotRewrites), 0LL);
            }
        }
        // 0.9.45: the materials' parts, as records after the geometries' own (a part: ST the texture rect, Tint the colour
        // range, LightmapST its optics); a geometry's Flags: bits 0-23 its first part, bits 24-27 how many
        {
            std::unordered_map<const std::vector<float>*, uint32_t> partStart;
            for (const auto& pending : partsPending)
            {
                const std::vector<float>& parts = *pending.second;
                const uint32_t count = static_cast<uint32_t>(std::min<size_t>(parts.size() / 12, 15));
                auto found = partStart.find(pending.second);
                uint32_t start;
                if (found != partStart.end())
                    start = found->second;
                else
                {
                    start = static_cast<uint32_t>(records.size());
                    for (uint32_t k = 0; k < count; k++)
                    {
                        GeometryRecord part = {};
                        part.texture = NoTexture;
                        part.meshSlot = NoTexture;
                        part.colorTexture = NoTexture;
                        part.lightmap = NoTexture;
                        part.emissionTexture = NoTexture;
                        memcpy(part.st, parts.data() + k * 12, sizeof(part.st));
                        memcpy(part.tint, parts.data() + k * 12 + 4, sizeof(part.tint));
                        memcpy(part.lightmapST, parts.data() + k * 12 + 8, sizeof(part.lightmapST));
                        records.push_back(part);
                    }
                    partStart[pending.second] = start;
                }
                if (start <= 0xFFFFFFu)
                    records[pending.first].flags = (start & 0xFFFFFFu) | (count << 24);
            }
        }

        // meshes no longer in the scene this frame is built from (only drop them for the newest scene)
        if (!work.snapshot || work.frame >= g_lastTracedFrame.load())
        {
            std::unordered_set<int> present;
            present.reserve(scene.meshes.size());
            for (const auto& entry : scene.meshes)
                present.insert(entry.first);
            for (auto it = b.meshes.begin(); it != b.meshes.end();)
            {
                if (present.count(it->first) == 0)
                {
                    for (UINT i = 0; i < FrameSlots; i++)
                        Discard(b, it->second.vertexUpload[i]);
                    Discard(b, it->second.indexUpload);
                    Discard(b, it->second.uvUpload);
                    Discard(b, it->second.uv1Upload);      // 0.7.1: was released at once (frames in flight may read it)
                    Discard(b, it->second.positionUpload);
                    Discard(b, it->second.prevPositionUpload); // 0.10.71: frames in flight may still read last frame's (motion)
                    Discard(b, it->second.skinPrev);
                    Discard(b, it->second.blas);
                    Discard(b, it->second.scratch);
                    Discard(b, it->second.skinRest);
                    Discard(b, it->second.skinInfluences);
                    Discard(b, it->second.skinSlots);
                    Discard(b, it->second.skinOut);
                    Discard(b, it->second.morphOffsets); // 2026-11-11
                    Discard(b, it->second.morphEntries);
                    GiveSlotBack(b, false, it->second.descriptorSlot);
                    auto micromaps = b.omms.find(it->first); // 0.9.78
                    if (micromaps != b.omms.end())
                    {
                        Discard(b, micromaps->second.array);
                        Discard(b, micromaps->second.scratch);
                        Discard(b, micromaps->second.input);
                        Discard(b, micromaps->second.descs);
                        Discard(b, micromaps->second.indices);
                        b.omms.erase(micromaps);
                    }
                    b.readyNormals.erase(it->first); // 0.10.71
                    it = b.meshes.erase(it);
                }
                else
                    ++it;
            }
        }

        const float time = g_time.load();
        const bool sceneMode = !instances.empty() && scene.camera.valid;
        g_statMeshes = sceneMode ? static_cast<int>(instances.size()) : 0;
        g_statTriangles = triangles;
        g_statBuilds = builds;
        // 2026-12-12: a frame with the camera and no mesh, said when a run of them ends (how many frames, so the runs without a
        // hang are counted too)
        {
            static UINT emptyFrom = 0, emptyFrames = 0;
            const bool empty = instances.empty() && scene.camera.valid && work.shadows;
            if (empty && emptyFrames++ == 0)
                emptyFrom = b.frameIndex;
            if (!empty && emptyFrames > 0)
            {
                Log("traced without any mesh (the camera there, the scene's meshes not): %u frames from frame %u (empty scene mode %d)", emptyFrames,
                    emptyFrom, g_emptyScene.load());
                emptyFrames = 0;
            }
        }
        const bool triangle = !sceneMode && (!scene.camera.valid || g_emptyScene.load() != 2);
        if (records.empty() && g_emptyScene.load() != 0)
        {
            // one record with no textures and no buffers, so the slot's buffer never goes out with its last scene's. That was the
            // keep-path hang (2026-12-12, 10 rounds each: the triangle with the old record 18 hangs, with a record of its own 0, no
            // triangle 0): the triangle's InstanceID is 0, record 0 was a mesh of the map just left, its buffers released, and the
            // hit's readers went to that memory
            GeometryRecord none = {};
            none.texture = none.meshSlot = none.colorTexture = none.lightmap = none.emissionTexture = NoSlot;
            records.push_back(none);
            recordOwners.resize(records.size());
        }
        if (!sceneMode)
        {
            instances.clear();
            instanceIds.clear();
        }
        if (triangle)
        {
            // nothing sent yet (title screen, menus): the milestone 1 test triangle
            const float angle = time * 0.8f;
            const float c = std::cos(angle), s = std::sin(angle);
            const float rotation[12] = {c, 0.0f, s, 0.0f, 0.0f, 1.0f, 0.0f, 0.0f, -s, 0.0f, c, 0.0f};
            D3D12_RAYTRACING_INSTANCE_DESC instance = {};
            WriteTransform(instance, rotation);
            instance.InstanceMask = MaskScene;
            instance.AccelerationStructure = b.testBlas->GetGPUVirtualAddress();
            instances.push_back(instance);
        }
        {
            float transform[12];
            PyramidTransform(time, transform);
            D3D12_RAYTRACING_INSTANCE_DESC instance = {};
            WriteTransform(instance, transform);
            instance.InstanceMask = MaskBadge;
            instance.InstanceContributionToHitGroupIndex = 1;
            instance.AccelerationStructure = b.pyramidBlas->GetGPUVirtualAddress();
            instances.push_back(instance);
        }
        {
            // 2026-12-12: what this frame's rays can meet (HangProbe.h)
            FrameNote& note = NewFrameNote(b.frameIndex, work.frame);
            note.sceneMode = sceneMode;
            note.triangle = triangle;
            note.shadows = shadows;
            note.occlusion = occlusion;
            note.meshesSent = static_cast<UINT>(scene.meshes.size());
            note.meshesHeld = static_cast<UINT>(b.meshes.size());
            note.instances = static_cast<UINT>(instances.size());
            note.sceneInstances = static_cast<UINT>(instanceIds.size());
            note.records = static_cast<UINT>(records.size());
            note.builds = builds;
            note.refits = g_statRefits.load();
            note.skinned = g_statSkinned.load();
            note.deferredMeshes = budget.deferredMeshes;
            note.deferredCopies = budget.deferredCopies;
            note.garbage = static_cast<UINT>(b.garbage.size());
            note.upscaler = g_upscaleBackend.load();
            for (int i = 0; i < 3; i++)
                note.camera[i] = scene.camera.position[i];
            SlotNote& held = g_slotNotes[slot];
            held.frame = b.frameIndex;
            held.instances = held.records = 0; // until the buffers are written below
            held.ids = instanceIds;
        }

        StageMark("meshes");
        // bottom levels done before the top level reads them
        D3D12_RESOURCE_BARRIER barrier = GlobalUavBarrier();
        b.list->ResourceBarrier(1, &barrier);

        // top level
        const UINT instanceCount = static_cast<UINT>(instances.size());
        if (!EnsureInstanceCapacity(b, slot, instanceCount))
            return false;
        memcpy(b.instanceData[slot], instances.data(), instances.size() * sizeof(D3D12_RAYTRACING_INSTANCE_DESC));
        g_slotNotes[slot].instances = instanceCount;
        g_foliageLodFar = lodFar; // 2026-11-11
        g_foliageLodNear = lodNear;
        D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS topInputs = {};
        topInputs.Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_TOP_LEVEL;
        topInputs.Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE;
        topInputs.NumDescs = instanceCount;
        topInputs.DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY;
        topInputs.InstanceDescs = b.instances[slot]->GetGPUVirtualAddress();
        D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO topInfo = {};
        b.dev12->GetRaytracingAccelerationStructurePrebuildInfo(&topInputs, &topInfo);
        const UINT64 tlasSize = Align(std::max<UINT64>(topInfo.ResultDataMaxSizeInBytes, 1), AsAlignment);
        const UINT64 tlasScratchSize = Align(std::max<UINT64>(topInfo.ScratchDataSizeInBytes, 1), AsAlignment);
        // one TLAS for all frames: frames run one after another on this queue, and each rebuilds it before tracing
        if (!b.tlas || b.tlasCapacity < tlasSize)
        {
            Discard(b, b.tlas);
            if (!CreateUavBuffer(b.dev12.Get(), tlasSize * 2, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE, b.tlas))
                return false;
            b.tlasCapacity = tlasSize * 2;
        }
        if (!b.tlasScratch || b.tlasScratchCapacity < tlasScratchSize)
        {
            Discard(b, b.tlasScratch);
            if (!CreateUavBuffer(b.dev12.Get(), tlasScratchSize * 2, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, b.tlasScratch))
                return false;
            b.tlasScratchCapacity = tlasScratchSize * 2;
        }
        D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC topBuild = {};
        topBuild.DestAccelerationStructureData = b.tlas->GetGPUVirtualAddress();
        topBuild.Inputs = topInputs;
        topBuild.ScratchAccelerationStructureData = b.tlasScratch->GetGPUVirtualAddress();
        MarkTrace(b, "top level"); // 2026-12-12
        b.list->BuildRaytracingAccelerationStructure(&topBuild, 0, nullptr);

        // constants
        FrameConstants constants = {};
        constants.cameraPos[0] = scene.camera.position[0];
        constants.cameraPos[1] = scene.camera.position[1];
        constants.cameraPos[2] = scene.camera.position[2];
        constants.cameraPos[3] = time;
        memcpy(constants.invViewProj, scene.camera.invViewProj, sizeof(constants.invViewProj));
        memcpy(constants.invGpuViewProj, scene.camera.invGpuViewProj, sizeof(constants.invGpuViewProj));
        for (int i = 0; i < 3; i++)
        {
            constants.lightDir[i] = scene.camera.light[i];
            constants.badgeCenter[i] = BadgeCenter[i];
        }
        constants.lightDir[3] = sceneMode ? 1.0f : 0.0f;
        {
            std::lock_guard<std::mutex> lock(g_sceneMutex);
            constants.params[0] = g_shadowBrightness;
            constants.params[1] = g_maxDistance;
            constants.shadowParams[1] = g_normalOffset;
            constants.shadowParams[2] = g_shadowStrength;
            constants.shadowParams[3] = g_contactGap;
            constants.aoParams[0] = g_aoRadius;
            constants.aoParams[1] = g_aoEnabled.load() ? static_cast<float>(g_aoRays) : -1.0f; // 2026-11-10: below 0, off
        }
        constants.aoParams[2] = occlusion ? 1.0f : 0.0f;
        // 0.6.1: the frame number turns the occlusion rays every frame; the previous camera finds each texel's history
        float viewProj[16] = {};
        const bool haveViewProj = occlusion && Invert4(scene.camera.invGpuViewProj, viewProj);
        // 2026-11-17 (RTB_SetRayFrame, test use: a converged still begun at the same random numbers in every run): taken
        // here with this frame's histories dropped, so the reservoirs' and histories' odd / even buffers start clean
        const long long rayFrame = g_rayFramePending.exchange(-1);
        if (rayFrame >= 0)
            b.aoFrame = static_cast<UINT>(rayFrame);
        constants.aoParams[3] = static_cast<float>(b.aoFrame & 0xFFFFFu);
        memcpy(constants.prevViewProj, b.prevViewProj, sizeof(constants.prevViewProj));
        for (int i = 0; i < 3; i++)
            constants.prevCameraPos[i] = b.prevCameraPos[i];
        const int orientation = EffectiveRows(); // 0.9.94
        const bool historyReset = g_historyReset.exchange(false) || rayFrame >= 0; // 0.9.87; 2026-11-17 RTB_SetRayFrame
        // 2026-11-11 a camera cut - the camera jumped to a new view (a scene's camera preset, an H position's, the render bot's
        // next shot) - starts the screen's histories afresh. They were taken over through the jump: a point's history is
        // found where the last frame's camera saw it, checked only by its distance to that camera within 2 % (10 cm from
        // 5 m), so from a far, side-on view the back of a body passed for its front, and the reflection the back's gold bikini
        // string had there came forward magnified onto the belly of the close-up: a pale arc continuing the string, as if seen
        // through the body (the skin line's look renders). A jump: more than 0.3 m or 20 degrees in one frame (a
        // hand-held camera turns a few degrees a frame)
        bool cameraCut = false;
        if (b.prevValid && haveViewProj)
        {
            float moved = 0.0f, turned = 0.0f, nowLength = 0.0f, prevLength = 0.0f;
            for (int i = 0; i < 3; i++)
            {
                float d = scene.camera.position[i] - b.prevCameraPos[i];
                moved += d * d;
                turned += viewProj[12 + i] * b.prevViewProj[12 + i]; // the clip w row: the view direction (perspective)
                nowLength += viewProj[12 + i] * viewProj[12 + i];
                prevLength += b.prevViewProj[12 + i] * b.prevViewProj[12 + i];
            }
            float cosine = nowLength > 1e-12f && prevLength > 1e-12f ? turned / sqrtf(nowLength * prevLength) : 1.0f;
            cameraCut = moved > 0.3f * 0.3f || cosine < 0.9397f;
        }
        constants.prevCameraPos[3] = occlusion && b.prevValid && haveViewProj && b.prevOrientation == orientation && !historyReset && !cameraCut ? 1.0f : 0.0f;
        // 0.6.6: indirect light, traced with the occlusion
        const bool indirect = occlusion && b.gi12 && b.giRaw12 && b.giHistory12[0] && b.giHistory12[1];
        {
            std::lock_guard<std::mutex> lock(g_sceneMutex);
            constants.giParams[0] = indirect && g_giEnabled ? 1.0f : 0.0f;
            constants.giParams[1] = static_cast<float>(g_giRays);
            constants.giParams[2] = g_giDistance;
            constants.giParams[3] = g_giCharacter;
            for (int i = 0; i < 3; i++)
                constants.giEnvironment[i] = g_giEnvironment[i];
            constants.giEnvironment[3] = g_giThroughAlpha.load() ? 1.0f : 0.0f;
            // 0.7.1: the room's lights and ambient
            const int lightCount = std::min(static_cast<int>(g_roomLights.size() / 16), MaxRoomLights);
            constants.roomParams[0] = static_cast<float>(lightCount);
            constants.roomParams[1] = g_roomGamma ? 1.0f : 0.0f;
            for (int i = 0; i < 3; i++)
            {
                for (int c = 0; c < 3; c++)
                    constants.roomAmbient[i][c] = g_roomAmbient[i][c];
                constants.roomAmbient[i][3] = g_skySun[i];
            }
            if (lightCount > 0)
                memcpy(constants.lights, g_roomLights.data(), static_cast<size_t>(lightCount) * 16 * sizeof(float));
            // 0.7.2: the bounces after the first; what a ray landing on a character sees, relative to the room's average
            const bool bounceValid = g_bounceValid.load();
            for (int i = 0; i < 3; i++)
                constants.bounce[i] = bounceValid ? g_bounceAverage[i].load() : 0.0f;
            constants.bounce[3] = g_bounceFeedback;
            constants.unified[0] = g_unified ? 1.0f : 0.0f;
            constants.unified[1] = g_unifiedAlbedo;
            constants.unified[2] = g_rayClamp.load();
            constants.unified[3] = g_unifiedExposure;
            constants.material[0] = g_bounceMaterial[0];
            constants.material[1] = g_bounceMaterial[1];
            constants.material[2] = static_cast<float>(g_keyBlockers);
            constants.material[3] = static_cast<float>(g_probeCount);
            for (int probe = 0; probe < 4; probe++)
                for (int c = 0; c < 3; c++)
                    constants.probes[probe][c] = g_probes[probe][c];
            constants.emission[0] = g_emissionStrength;
            // 0.9.67: the lights' visibility history needs its textures and the occlusion's history (which says where the
            // surface was)
            constants.emission[1] = occlusion && b.lightRaw12 && b.lightHistory12[0] && b.lightHistory12[1] ? 1.0f : 0.0f;
            constants.emission[2] = g_lampGlassGlowOnly ? 1.0f : 0.0f; // 0.10.34
            constants.emission[3] = g_glossyBounce ? 1.0f : 0.0f;      // 2026-11-13
            for (int i = 0; i < 4; i++)
                constants.reflection[i] = g_reflection[i];
            constants.reflection[0] = g_reflEnabled.load() ? 1.0f : 0.0f;
            for (int w = 0; w < 4; w++)
            {
                for (int c = 0; c < 4; c++)
                    constants.waterRects[w][c] = g_water[w][c];
                constants.waterHeights[w] = g_water[w][4];
            }
            constants.waterParams[0] = static_cast<float>(g_waterCount);
            constants.waterParams[1] = g_waterSmoothness;
            constants.waterParams[2] = g_waterWind;
            for (int c = 0; c < 4; c++)
                constants.waterWave[c] = g_waterWave[c];
            constants.waterParams[3] = static_cast<float>(g_debugView.load()); // 0.9.47: the debug view (7: reflection primary hits)
            for (int c = 0; c < 4; c++)
            {
                constants.skySunHue[c] = g_skySunHue[c];
                constants.indoorCap[c] = g_indoorCap[c];
                constants.indoorRect[c] = g_indoorRect[c];
                constants.fogParams[c] = g_fogParams[c];
                constants.restirParams[c] = g_restirParams[c];
                for (int r = 0; r < 3; r++)
                    constants.cloudParams[r][c] = g_cloudParams[r][c];
                constants.perfParams[c] = g_perfParams[c];
                constants.emitterParams[c] = g_emitterParams[c];
                constants.skinParams[c] = g_skinParams[c]; // stage 2 (the skin line)
                constants.skinScatter[c] = g_skinScatter[c]; // 2026-12-13
                constants.skinSlab[c] = g_skinSlab[c];
                constants.skinSlab[4 + c] = g_skinSlab[4 + c];
                for (int r = 0; r < 6; r++)
                    constants.skinTissues[r][c] = g_skinTissues[r * 4 + c];
                constants.diParams[c] = g_diParams[c]; // 0.10.53
                constants.manyFilterParams[c] = g_manyFilterParams[c]; // 0.10.57
            constants.rtScale[0] = static_cast<float>(b.rtScale); // 2026-11-11
            constants.rtScale[1] = g_giInterleave.load() ? 1.0f : 0.0f; // 2026-11-11: GIRayGen's tiles
            // 2026-11-13: zw this frame's jitter less the history camera's (screen UV, y up): ScreenMotionRayGen takes it out
            constants.rtScale[2] = scene.camera.jitter[0] - b.prevJitter[0];
            constants.rtScale[3] = scene.camera.jitter[1] - b.prevJitter[1];
            }
            constants.manyFilterParams[3] += 4.0f * static_cast<float>(g_giReuseHidden.load() & 3); // 2026-11-17: bits 2 - 3
            constants.manyFilterParams[3] += g_historyBetween.load() != 0 ? 16.0f : 0.0f;            // 2026-12-16: bit 4
            constants.manyFilterParams[3] += g_freshHelp.load() != 0 ? 32.0f : 0.0f;                 // 2026-12-16: bit 5
            constants.manyFilterParams[3] += g_steadyIndirect.load() != 0 ? 64.0f : 0.0f;            // 2026-12-16: bit 6
            constants.manyFilterParams[3] += 128.0f * static_cast<float>(g_steadyReflections.load() & 15); // bits 7 - 10
            constants.manyFilterParams[3] += g_steadyDirect.load() != 0 ? 2048.0f : 0.0f; // bit 11
            if (!b.skinTrans12)
                constants.skinParams[0] = 0.0f;
            if (!b.skinScatter12)
                constants.skinScatter[0] = 0.0f;
            // 0.10.29: lights 4 - 15 direct only with their textures (else they stay with the indirect light)
            if (!(b.many12 && b.manyHistory12[0] && b.manyHistory12[1]))
                constants.emitterParams[3] = 0.0f;
            // 0.10.53: ReSTIR DI with lights 4 - 15 direct and its reservoirs; its history once a frame has written it
            if (constants.diParams[0] > 0.5f)
                constants.diParams[0] = constants.emitterParams[3] > 0.5f && b.diReservoirs12[0] && b.diReservoirs12[1] ?
                                        (b.diReservoirFrames > 0 ? 2.0f : 1.0f) : 0.0f;
            // 0.10.28: the reference's frames so far; the camera moved (its place or its matrix): from the start again
            if (constants.perfParams[2] > 0.5f)
            {
                float cam[20];
                memcpy(cam, scene.camera.position, 3 * sizeof(float));
                memcpy(cam + 3, scene.camera.invGpuViewProj, 16 * sizeof(float));
                cam[19] = constants.perfParams[2];
                bool moved = false;
                for (int k = 0; k < 20; k++)
                    moved = moved || std::fabs(cam[k] - b.referenceCamera[k]) > 1e-5f * (1.0f + std::fabs(cam[k]));
                if (moved)
                    b.referenceFrames = 0;
                memcpy(b.referenceCamera, cam, sizeof(cam));
                constants.perfParams[3] = static_cast<float>(b.referenceFrames);
                b.referenceFrames++;
            }
            else
                b.referenceFrames = 0;
            // 0.10.15: the reservoirs' history only once a frame has written it
            if (constants.restirParams[0] > 0.5f)
                constants.restirParams[0] = b.giReservoirs12[0] && b.giReservoirs12[1] ? (b.giReservoirFrames > 0 ? 2.0f : 1.0f) : 0.0f;
            for (int i = 0; i < 3; i++)
                constants.probeVolume[i] = static_cast<float>(g_probeBase[i]);
            constants.probeVolume[3] = g_probeSpacing;
            constants.probeParams[0] = g_probesOn && b.probeRays12 ? (g_probesThird ? 2.0f : 1.0f) : 0.0f; // 0.10.32: 2 from the third bounce
            constants.probeParams[1] = g_probeHysteresis;
            constants.probeParams[2] = g_historyScale.exchange(1.0f); // 0.9.85
            constants.probeParams[3] = historyReset ? 1.0f : 0.0f;     // 0.9.87: every probe starts afresh
            // a new random turn of the rays each frame (a random unit quaternion)
            {
                auto next = [&]() {
                    g_probeRandom ^= g_probeRandom << 13;
                    g_probeRandom ^= g_probeRandom >> 17;
                    g_probeRandom ^= g_probeRandom << 5;
                    return static_cast<float>(g_probeRandom & 0xFFFFFF) / 16777216.0f;
                };
                const float u1 = next(), u2 = next() * 6.2831853f, u3 = next() * 6.2831853f;
                const float a = std::sqrt(1.0f - u1), c = std::sqrt(u1);
                const float x = a * std::sin(u2), y = a * std::cos(u2), z = c * std::sin(u3), w = c * std::cos(u3);
                const float m[3][3] = {{1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)},
                                       {2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)},
                                       {2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)}};
                for (int r = 0; r < 3; r++)
                    for (int col = 0; col < 3; col++)
                        constants.probeRotation[r][col] = m[r][col];
            }
            constants.roomParams[3] = g_keyOnRoom;
            constants.roomParams[2] = g_giCharacter / 0.35f;
        }
        constants.params[2] = 0.004f;
        // the mask view needs this frame's mask: only on frames that trace it
        const bool maskView = shadows && g_previewWanted.load() && g_previewMask.load();
        const bool litView = g_previewWanted.load() && g_previewLit.load(); // 0.8.2
        constants.params[3] = maskView ? 1.0f : litView ? 2.0f : 0.0f;
        constants.shadowParams[0] = EffectiveRows() == 1 ? 1.0f : 0.0f; // 0.9.94: undecided: the last decided
        // 0.10.21: the nearest glowing pieces (their transform's origin from the camera) become the frame's emitters; not a
        // lamp's own glass or shade (within 1.5 m of a point or spot light: that light is already the bulb, and the glass
        // drawn glowing is how it looks; both as lights counted the lamp twice: the night lobby 16 % brighter)
        UINT emitterCount = 0;
        {
            const float* eye = scene.camera.position;
            auto distance2 = [eye](const EmitterRangeCpu& e) {
                float dx = e.rows[3] - eye[0], dy = e.rows[7] - eye[1], dz = e.rows[11] - eye[2];
                return dx * dx + dy * dy + dz * dz;
            };
            const int lamps = static_cast<int>(constants.roomParams[0] + 0.5f);
            auto nearLamp = [&](const EmitterRangeCpu& e) {
                for (int i = 0; i < lamps && i < MaxRoomLights; i++)
                {
                    const float* l = constants.lights[i];
                    // 0.10.50: lamps only (type 2.25 / 3.25): a map's daylight spot by a window (type 3) has no glass
                    if (l[3] < 1.5f || l[3] - std::floor(l[3]) < 0.1f)
                        continue;
                    float dx = e.rows[3] - l[0], dy = e.rows[7] - l[1], dz = e.rows[11] - l[2];
                    if (dx * dx + dy * dy + dz * dz < 1.5f * 1.5f)
                        return true;
                }
                return false;
            };
            // 0.10.34: and marked: the bounces leave a lamp's own glass out too (BounceGlow in RtShaders.hlsl)
            for (const EmitterRangeCpu& e : emitterCandidates)
                if (e.record < records.size() && nearLamp(e))
                    records[e.record].flags |= 0x20000000u;
            emitterCandidates.erase(std::remove_if(emitterCandidates.begin(), emitterCandidates.end(), nearLamp), emitterCandidates.end());
            if (emitterCandidates.size() > MaxEmitters)
            {
                std::nth_element(emitterCandidates.begin(), emitterCandidates.begin() + MaxEmitters, emitterCandidates.end(),
                                 [&](const EmitterRangeCpu& x, const EmitterRangeCpu& y) { return distance2(x) < distance2(y); });
                emitterCandidates.resize(MaxEmitters);
            }
            emitterCount = static_cast<UINT>(emitterCandidates.size());
            if (emitterCount > 0 && b.emitterData[slot])
            {
                memcpy(b.emitterData[slot], emitterCandidates.data(), emitterCount * sizeof(EmitterRangeCpu));
                for (const EmitterRangeCpu& e : emitterCandidates)
                    if (e.record < records.size())
                        records[e.record].flags |= 0x10000000u;
            }
        }
        constants.emitterParams[0] = static_cast<float>(emitterCount);
        // 2026-11-14 (the keep-path GPU hang, the first traversal after a kept map change: a NaN or an infinity in a ray never
        // ends its traversal): every constant must be finite. One that is not is logged by its field (not changed: see below)
        {
            struct Field { const char* name; size_t offset; };
            static const Field fields[] = {
                {"cameraPos", offsetof(FrameConstants, cameraPos)}, {"invViewProj", offsetof(FrameConstants, invViewProj)},
                {"lightDir", offsetof(FrameConstants, lightDir)}, {"params", offsetof(FrameConstants, params)},
                {"badgeCenter", offsetof(FrameConstants, badgeCenter)}, {"invGpuViewProj", offsetof(FrameConstants, invGpuViewProj)},
                {"shadowParams", offsetof(FrameConstants, shadowParams)}, {"aoParams", offsetof(FrameConstants, aoParams)},
                {"prevViewProj", offsetof(FrameConstants, prevViewProj)}, {"prevCameraPos", offsetof(FrameConstants, prevCameraPos)},
                {"giParams", offsetof(FrameConstants, giParams)}, {"giEnvironment", offsetof(FrameConstants, giEnvironment)},
                {"roomParams", offsetof(FrameConstants, roomParams)}, {"roomAmbient", offsetof(FrameConstants, roomAmbient)},
                {"lights", offsetof(FrameConstants, lights)}, {"bounce", offsetof(FrameConstants, bounce)},
                {"unified", offsetof(FrameConstants, unified)}, {"material", offsetof(FrameConstants, material)},
                {"probes", offsetof(FrameConstants, probes)}, {"emission", offsetof(FrameConstants, emission)},
                {"reflection", offsetof(FrameConstants, reflection)}, {"probeVolume", offsetof(FrameConstants, probeVolume)},
                {"probeParams", offsetof(FrameConstants, probeParams)}, {"probeRotation", offsetof(FrameConstants, probeRotation)},
                {"waterRects", offsetof(FrameConstants, waterRects)}, {"waterHeights", offsetof(FrameConstants, waterHeights)},
                {"waterParams", offsetof(FrameConstants, waterParams)}, {"skySunHue", offsetof(FrameConstants, skySunHue)},
                {"indoorCap", offsetof(FrameConstants, indoorCap)}, {"indoorRect", offsetof(FrameConstants, indoorRect)},
                {"fogParams", offsetof(FrameConstants, fogParams)}, {"restirParams", offsetof(FrameConstants, restirParams)},
                {"cloudParams", offsetof(FrameConstants, cloudParams)}, {"perfParams", offsetof(FrameConstants, perfParams)},
                {"emitterParams", offsetof(FrameConstants, emitterParams)}, {"skinParams", offsetof(FrameConstants, skinParams)},
                {"skinSlab", offsetof(FrameConstants, skinSlab)}, {"diParams", offsetof(FrameConstants, diParams)},
                {"manyFilterParams", offsetof(FrameConstants, manyFilterParams)}, {"rtScale", offsetof(FrameConstants, rtScale)},
                {"skinTissues", offsetof(FrameConstants, skinTissues)}, {"waterWave", offsetof(FrameConstants, waterWave)},
                {"skinScatter", offsetof(FrameConstants, skinScatter)}};
            float* values = reinterpret_cast<float*>(&constants);
            const size_t count = sizeof(FrameConstants) / sizeof(float);
            static double lastLogged = -1.0e9;
            const size_t lightsFirst = offsetof(FrameConstants, lights) / sizeof(float);
            const size_t lightsEnd = lightsFirst + sizeof(constants.lights) / sizeof(float);
            for (size_t i = 0; i < count; i++)
            {
                if (std::isfinite(values[i]))
                    continue;
                // each light's float 12 is its culling mask's bits (RtBridgePlugin: BitConverter, the shader's asuint): -1, every
                // layer, reads as a NaN and is meant. Left as it is (2026-11-14: made 0 it turned the unified light's mask to none)
                if (i >= lightsFirst && i < lightsEnd && (i - lightsFirst) % 16u == 12u)
                    continue;
                const size_t offset = i * sizeof(float);
                const char* name = "?";
                size_t start = 0;
                for (const Field& f : fields)
                    if (f.offset <= offset && f.offset >= start)
                    {
                        name = f.name;
                        start = f.offset;
                    }
                // 2026-11-14 (found at a merge): said, never changed. Other fields may carry bits as floats too (asuint), as
                // the lights' masks do; made 0 in normal play, such a field would go wrong silently - a diagnostic must not
                if (NowMs() - lastLogged > 1000.0)
                {
                    lastLogged = NowMs();
                    Log("frame constants: %s[%u] is not finite (%f) in frame %u (left as it is: it may be bits)", name,
                        static_cast<unsigned>((offset - start) / sizeof(float)), values[i], static_cast<unsigned>(b.frameIndex));
                }
            }
        }
        memcpy(b.constantsData[slot], &constants, sizeof(constants));

        // the geometry records (never empty: the root SRV needs a buffer)
        if (!EnsureRecordCapacity(b, slot, static_cast<UINT>(records.size())))
            return false;
        if (!records.empty())
            memcpy(b.recordData[slot], records.data(), records.size() * sizeof(GeometryRecord));
        g_slotNotes[slot].records = static_cast<UINT>(records.size());

        // textures: the ones written become UAVs, the depth copy and the alpha copies shader resources
        std::vector<D3D12_RESOURCE_BARRIER> before;
        before.push_back(GlobalUavBarrier());
        before.push_back(Transition(b.output12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS));
        before.push_back(Transition(b.badge12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS));
        for (ID3D12Resource* texture : cutOutTextures)
            before.push_back(Transition(texture, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE));
        if (shadows)
        {
            before.push_back(Transition(b.mask12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS));
            if (b.lightMask12)
                before.push_back(Transition(b.lightMask12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS));
            before.push_back(Transition(b.depth12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE));
            before.push_back(Transition(b.counters.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_DEST));
        }
        if (occlusion)
        {
            before.push_back(Transition(b.ao12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS));
            before.push_back(Transition(b.roomAo12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS));
            if (b.gi12)
                before.push_back(Transition(b.gi12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS));
            if (b.refl12)
                before.push_back(Transition(b.refl12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS));
        }
        b.list->ResourceBarrier(static_cast<UINT>(before.size()), before.data());
        if (shadows)
        {
            b.list->CopyBufferRegion(b.counters.Get(), 0, b.countersZero.Get(), 0, CounterCount * sizeof(uint32_t));
            D3D12_RESOURCE_BARRIER toUav = Transition(b.counters.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            b.list->ResourceBarrier(1, &toUav);
        }
        // 0.10.68: the builds end here; what is recorded from here to stamp 1 (the liquid line's simulation, which sets its own
        // root signature and heaps) is timed as its own step
        b.list->EndQuery(b.timestamps.Get(), D3D12_QUERY_TYPE_TIMESTAMP, stampBase + 13);

        // the liquid line (Liquid.h): after the top level (built above, done with the barrier just before), before the ray
        // tracing passes; its own root signature and pipelines, a UAV barrier at its end. Only in camera frames (the
        // snapshot carries the game's time); the other frames tell it that the poses in between are not its own
        {
            liquid::FrameInputs liquidFrame;
            liquidFrame.list = b.list.Get();
            liquidFrame.slot = slot;
            liquidFrame.frame = work.frame;
            liquidFrame.camera = work.snapshot != nullptr && scene.camera.valid && sceneMode;
            liquidFrame.tlas = b.tlas->GetGPUVirtualAddress();
            liquidFrame.records = b.records[slot]->GetGPUVirtualAddress();
            liquidFrame.recordCount = static_cast<UINT>(records.size());
            recordOwners.resize(records.size()); // the materials' parts: no mesh
            liquidFrame.owners = &recordOwners;
            liquidFrame.heap = b.heap.Get();
            liquidFrame.depthReadable = shadows;
            liquidFrame.depthWidth = b.depthWidth;
            liquidFrame.depthHeight = b.depthHeight;
            liquidFrame.bottomUp = EffectiveRows() == 1;
            memcpy(liquidFrame.cameraPos, scene.camera.position, sizeof(liquidFrame.cameraPos));
            memcpy(liquidFrame.invGpuViewProj, scene.camera.invGpuViewProj, sizeof(liquidFrame.invGpuViewProj));
            liquidFrame.viewProjValid = scene.camera.valid && Invert4(scene.camera.invGpuViewProj, liquidFrame.viewProj);
            StageMark("passes before the liquid");
            liquid::Record(liquidFrame);
            StageMark("liquid");
        }

        ID3D12DescriptorHeap* heaps[] = {b.heap.Get()};
        b.list->SetDescriptorHeaps(1, heaps);
        b.list->SetComputeRootSignature(b.rootSignature.Get());
        b.list->SetComputeRootDescriptorTable(0, b.heap->GetGPUDescriptorHandleForHeapStart());
        b.list->SetComputeRootShaderResourceView(1, b.tlas->GetGPUVirtualAddress());
        b.list->SetComputeRootConstantBufferView(2, b.constants[slot]->GetGPUVirtualAddress());
        b.list->SetComputeRootUnorderedAccessView(3, b.counters->GetGPUVirtualAddress());
        b.list->SetComputeRootShaderResourceView(4, b.records[slot]->GetGPUVirtualAddress());
        // 0.10.15: the reservoirs (the counters' buffer stands in while there are none: never read then)
        b.list->SetComputeRootUnorderedAccessView(5, (b.giReservoirs12[0] ? b.giReservoirs12[0] : b.counters)->GetGPUVirtualAddress());
        b.list->SetComputeRootUnorderedAccessView(6, (b.giReservoirs12[1] ? b.giReservoirs12[1] : b.counters)->GetGPUVirtualAddress());
        b.list->SetComputeRootUnorderedAccessView(7, b.cloudMaps12->GetGPUVirtualAddress()); // 0.10.18
        b.list->SetComputeRootShaderResourceView(8, b.emitters[slot]->GetGPUVirtualAddress()); // 0.10.21
        b.list->SetComputeRootUnorderedAccessView(9, b.emitterPower12->GetGPUVirtualAddress());
        b.list->SetComputeRootUnorderedAccessView(10, (b.diReservoirs12[0] ? b.diReservoirs12[0] : b.counters)->GetGPUVirtualAddress()); // 0.10.53
        b.list->SetComputeRootUnorderedAccessView(11, (b.diReservoirs12[1] ? b.diReservoirs12[1] : b.counters)->GetGPUVirtualAddress());
        b.list->SetPipelineState1(b.pipeline.Get());

        D3D12_DISPATCH_RAYS_DESC dispatch = {};
        dispatch.MissShaderTable.StartAddress = b.missTable;
        dispatch.MissShaderTable.SizeInBytes = 2 * RecordSize;
        dispatch.MissShaderTable.StrideInBytes = RecordSize;
        dispatch.HitGroupTable.StartAddress = b.hitTable;
        dispatch.HitGroupTable.SizeInBytes = 2 * RecordSize;
        dispatch.HitGroupTable.StrideInBytes = RecordSize;
        dispatch.RayGenerationShaderRecord.SizeInBytes = RecordSize;
        dispatch.Depth = 1;
        b.list->EndQuery(b.timestamps.Get(), D3D12_QUERY_TYPE_TIMESTAMP, stampBase + 1);
        // 0.8.2: a barrier after each step, so each timestamp closes its own step (shadows, rays, history, filter, preview)
        D3D12_RESOURCE_BARRIER stepDone = GlobalUavBarrier();
        // 0.10.18: the clouds' maps first (the shadows, the indirect light, the probes and the air all read them)
        if (constants.cloudParams[1][3] > 0.5f)
        {
            dispatch.RayGenerationShaderRecord.StartAddress = b.cloudMapRayGenRecord;
            dispatch.Width = CloudMapWidth;
            dispatch.Height = CloudMapRows;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
        }
        // 0.10.21: the emitters' power, then their running sum (the indirect light's pass picks by it)
        if (constants.emitterParams[0] > 0.5f && constants.emitterParams[1] > 0.5f)
        {
            dispatch.RayGenerationShaderRecord.StartAddress = b.emitterPowerRayGenRecord;
            dispatch.Width = static_cast<UINT>(constants.emitterParams[0]);
            dispatch.Height = 1;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
            dispatch.RayGenerationShaderRecord.StartAddress = b.emitterCdfRayGenRecord;
            dispatch.Width = 1;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
        }
        if (shadows)
        {
            dispatch.RayGenerationShaderRecord.StartAddress = b.shadowRayGenRecord;
            dispatch.Width = b.depthWidth;
            dispatch.Height = b.depthHeight;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
            // 0.9.67: the lights' visibility blended with its history (rewrites the light mask)
            if (occlusion && b.lightRaw12 && b.lightHistory12[0] && b.lightHistory12[1])
            {
                dispatch.RayGenerationShaderRecord.StartAddress = b.lightTemporalRayGenRecord;
                DispatchNamed(b, dispatch);
                b.list->ResourceBarrier(1, &stepDone);
            }
        }
        b.list->EndQuery(b.timestamps.Get(), D3D12_QUERY_TYPE_TIMESTAMP, stampBase + 2);
        if (occlusion)
        {
            // half-size occlusion rays, then the history, then the filter
            dispatch.RayGenerationShaderRecord.StartAddress = b.aoRayGenRecord;
            dispatch.Width = b.aoWidth;
            dispatch.Height = b.aoHeight;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
            // 2026-11-11: super resolution's motion vectors at the depth's size from the motion the occlusion rays just found
            // (ScreenMotionRayGen: no rays of its own), into the upscaler's motion texture: no second pass of the characters
            ID3D12Resource* screenMotion = UpscaleRayMotionTarget(b.depthWidth, b.depthHeight);
            if (screenMotion)
            {
                if (b.screenMotionBound != screenMotion)
                {
                    WriteUav(b, screenMotion, DXGI_FORMAT_R16G16_FLOAT, HeapScreenMotion);
                    b.screenMotionBound = screenMotion;
                }
                D3D12_RESOURCE_BARRIER toWrite = Transition(screenMotion, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
                b.list->ResourceBarrier(1, &toWrite);
                dispatch.RayGenerationShaderRecord.StartAddress = b.screenMotionRayGenRecord;
                dispatch.Width = b.depthWidth;
                dispatch.Height = b.depthHeight;
                DispatchNamed(b, dispatch);
                D3D12_RESOURCE_BARRIER back[2] = {stepDone, Transition(screenMotion, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON)};
                b.list->ResourceBarrier(2, back);
                dispatch.Width = b.aoWidth;
                dispatch.Height = b.aoHeight;
                g_upscaleRayMotionFrames++;
            }
        }
        b.list->EndQuery(b.timestamps.Get(), D3D12_QUERY_TYPE_TIMESTAMP, stampBase + 3);
        if (occlusion && b.probeRays12 && probesOn)
        {
            // 0.9.2: the probe volume: its rays, which probes are inside geometry or new to their cell, then their irradiance
            // and distance tiles
            dispatch.RayGenerationShaderRecord.StartAddress = b.probeRayGenRecord;
            dispatch.Width = ProbeRaysPer;
            dispatch.Height = ProbeCount;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
            dispatch.RayGenerationShaderRecord.StartAddress = b.probeStateRayGenRecord;
            dispatch.Width = ProbeCount;
            dispatch.Height = 1;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
            dispatch.RayGenerationShaderRecord.StartAddress = b.probeIrradianceRayGenRecord;
            dispatch.Width = ProbeTilesPerRow * ProbeIrradianceTile;
            dispatch.Height = ProbeCount / ProbeTilesPerRow * ProbeIrradianceTile;
            DispatchNamed(b, dispatch);
            dispatch.RayGenerationShaderRecord.StartAddress = b.probeDistanceRayGenRecord;
            dispatch.Width = ProbeTilesPerRow * ProbeDistanceTile;
            dispatch.Height = ProbeCount / ProbeTilesPerRow * ProbeDistanceTile;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
            // 0.10.18: this frame's irradiance and distance into the copies the hits read through the sampler
            if (b.probeIrradianceCopy12 && b.probeDistanceCopy12)
            {
                D3D12_RESOURCE_BARRIER toCopy[4] = {
                    Transition(b.probeIrradiance12.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE),
                    Transition(b.probeDistance12.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE),
                    Transition(b.probeIrradianceCopy12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COPY_DEST),
                    Transition(b.probeDistanceCopy12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COPY_DEST)};
                b.list->ResourceBarrier(4, toCopy);
                b.list->CopyResource(b.probeIrradianceCopy12.Get(), b.probeIrradiance12.Get());
                b.list->CopyResource(b.probeDistanceCopy12.Get(), b.probeDistance12.Get());
                D3D12_RESOURCE_BARRIER back[4] = {
                    Transition(b.probeIrradiance12.Get(), D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS),
                    Transition(b.probeDistance12.Get(), D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS),
                    Transition(b.probeIrradianceCopy12.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE),
                    Transition(b.probeDistanceCopy12.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE)};
                b.list->ResourceBarrier(4, back);
            }
        }
        b.list->EndQuery(b.timestamps.Get(), D3D12_QUERY_TYPE_TIMESTAMP, stampBase + 4);
        if (occlusion)
        {
            // 0.8.4: the indirect light's rays, a step of their own (timed apart from the occlusion's)
            dispatch.RayGenerationShaderRecord.StartAddress = b.giRayGenRecord;
            dispatch.Width = b.aoWidth;
            dispatch.Height = b.aoHeight;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
            // 0.10.15: ReSTIR GI's spatial reuse: the neighbours' reservoirs, then the light that reaches (into GIRaw)
            if (constants.restirParams[0] > 0.5f && constants.giParams[0] > 0.5f)
            {
                dispatch.RayGenerationShaderRecord.StartAddress = b.giSpatialRayGenRecord;
                DispatchNamed(b, dispatch);
                b.list->ResourceBarrier(1, &stepDone);
                b.giReservoirFrames++;
            }
            else
                b.giReservoirFrames = 0;
        }
        b.list->EndQuery(b.timestamps.Get(), D3D12_QUERY_TYPE_TIMESTAMP, stampBase + 5);
        if (occlusion && b.refl12 && b.reflRaw12 && b.reflHistory12[0] && b.reflHistory12[1])
        {
            // 0.9.1: reflections: the rays, their history, the filter (before the occlusion's history: the rays read last
            // frame's indirect light and history where their hits were on screen)
            dispatch.RayGenerationShaderRecord.StartAddress = b.reflRayGenRecord;
            dispatch.Width = b.aoWidth;
            dispatch.Height = b.aoHeight;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
            dispatch.RayGenerationShaderRecord.StartAddress = b.reflTemporalRayGenRecord;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
            dispatch.RayGenerationShaderRecord.StartAddress = b.reflFilterRayGenRecord;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
        }
        b.list->EndQuery(b.timestamps.Get(), D3D12_QUERY_TYPE_TIMESTAMP, stampBase + 10); // 0.10.67
        // 0.10.28: the reference path tracer in the air's light's place (its texture replaces the picture)
        const bool reference = occlusion && b.fog12 && b.fogHistory12[0] && b.fogHistory12[1] && constants.perfParams[2] > 0.5f;
        if (reference)
        {
            dispatch.RayGenerationShaderRecord.StartAddress = b.referenceRayGenRecord;
            dispatch.Width = b.aoWidth;
            dispatch.Height = b.aoHeight;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
        }
        // 0.10.13: the air's light (the march along the view rays and its history); 0.10.26: then filtered into the result
        else if (occlusion && b.fog12 && b.fogHistory12[0] && b.fogHistory12[1] && constants.fogParams[0] > 0.5f)
        {
            dispatch.RayGenerationShaderRecord.StartAddress = b.fogRayGenRecord;
            dispatch.Width = b.aoWidth;
            dispatch.Height = b.aoHeight;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
            dispatch.RayGenerationShaderRecord.StartAddress = b.fogFilterRayGenRecord;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
        }
        b.list->EndQuery(b.timestamps.Get(), D3D12_QUERY_TYPE_TIMESTAMP, stampBase + 11); // 0.10.67
        // 0.10.29: lights 4 - 15 direct
        if (occlusion && b.many12 && b.manyHistory12[0] && b.manyHistory12[1] && constants.emitterParams[3] > 0.5f)
        {
            dispatch.RayGenerationShaderRecord.StartAddress = b.manyLightRayGenRecord;
            dispatch.Width = b.aoWidth;
            dispatch.Height = b.aoHeight;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
            // 0.10.53: ReSTIR DI: the neighbours' reservoirs, the light, the history
            if (constants.diParams[0] > 0.5f)
            {
                dispatch.RayGenerationShaderRecord.StartAddress = b.manySpatialRayGenRecord;
                DispatchNamed(b, dispatch);
                b.list->ResourceBarrier(1, &stepDone);
                b.diReservoirFrames++;
            }
            else
                b.diReservoirFrames = 0;
            dispatch.RayGenerationShaderRecord.StartAddress = b.manyFilterRayGenRecord;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
        }
        b.list->EndQuery(b.timestamps.Get(), D3D12_QUERY_TYPE_TIMESTAMP, stampBase + 12); // 0.10.67
        // stage 2 (the skin line): the light through thin skin (ears, fingers against the light)
        if (occlusion && b.skinTrans12 && constants.skinParams[0] > 0.5f)
        {
            dispatch.RayGenerationShaderRecord.StartAddress = b.skinTransRayGenRecord;
            dispatch.Width = b.aoWidth;
            dispatch.Height = b.aoHeight;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
        }
        // 2026-12-13 (the skin line): the skin's light scattered under it, traced (the same step's time as the light through)
        if (occlusion && b.skinScatter12 && constants.skinScatter[0] > 0.5f)
        {
            dispatch.RayGenerationShaderRecord.StartAddress = b.skinScatterRayGenRecord;
            dispatch.Width = b.aoWidth;
            dispatch.Height = b.aoHeight;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
        }
        b.list->EndQuery(b.timestamps.Get(), D3D12_QUERY_TYPE_TIMESTAMP, stampBase + 6);
        if (occlusion)
        {
            // 0.6.1: blended into the history (reprojected)
            dispatch.RayGenerationShaderRecord.StartAddress = b.aoTemporalRayGenRecord;
            dispatch.Width = b.aoWidth;
            dispatch.Height = b.aoHeight;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
        }
        b.list->EndQuery(b.timestamps.Get(), D3D12_QUERY_TYPE_TIMESTAMP, stampBase + 7);
        if (occlusion)
        {
            // 0.8.2: the a-trous filter, three passes (steps 1, 2, 4)
            dispatch.RayGenerationShaderRecord.StartAddress = b.aoBlurRayGenRecord;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
            dispatch.RayGenerationShaderRecord.StartAddress = b.aoFilter2RayGenRecord;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
            dispatch.RayGenerationShaderRecord.StartAddress = b.aoFilter4RayGenRecord;
            DispatchNamed(b, dispatch);
            b.list->ResourceBarrier(1, &stepDone);
        }
        b.list->EndQuery(b.timestamps.Get(), D3D12_QUERY_TYPE_TIMESTAMP, stampBase + 8);
        if (g_previewWanted.load() || !shadows)
        {
            dispatch.RayGenerationShaderRecord.StartAddress = b.rayGenRecord;
            dispatch.Width = b.width;
            dispatch.Height = b.height;
            DispatchNamed(b, dispatch);
        }
        b.list->EndQuery(b.timestamps.Get(), D3D12_QUERY_TYPE_TIMESTAMP, stampBase + 9);
        dispatch.RayGenerationShaderRecord.StartAddress = b.badgeRayGenRecord;
        dispatch.Width = BadgeSize;
        dispatch.Height = BadgeSize;
        DispatchNamed(b, dispatch);
        b.list->ResolveQueryData(b.timestamps.Get(), D3D12_QUERY_TYPE_TIMESTAMP, stampBase, TimestampsPerSlot, b.timestampReadback.Get(),
                                 static_cast<UINT64>(stampBase) * sizeof(UINT64));

        liquid::EndFrame(b.list.Get()); // the liquid line: its wetness atlas back to Direct3D 11 after the passes that read it
        std::vector<D3D12_RESOURCE_BARRIER> after;
        after.push_back(Transition(b.output12.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON));
        after.push_back(Transition(b.badge12.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON));
        for (ID3D12Resource* texture : cutOutTextures)
            after.push_back(Transition(texture, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON));
        if (shadows)
        {
            after.push_back(Transition(b.mask12.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON));
            if (b.lightMask12)
                after.push_back(Transition(b.lightMask12.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON));
            after.push_back(Transition(b.depth12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON));
            after.push_back(Transition(b.counters.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE));
        }
        if (occlusion)
        {
            after.push_back(Transition(b.ao12.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON));
            after.push_back(Transition(b.roomAo12.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON));
            if (b.gi12)
                after.push_back(Transition(b.gi12.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON));
            if (b.refl12)
                after.push_back(Transition(b.refl12.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON));
        }
        b.list->ResourceBarrier(static_cast<UINT>(after.size()), after.data());
        if (shadows)
        {
            b.list->CopyBufferRegion(b.countersReadback.Get(), static_cast<UINT64>(slot) * CounterCount * sizeof(uint32_t), b.counters.Get(), 0,
                                     CounterCount * sizeof(uint32_t));
            D3D12_RESOURCE_BARRIER back = Transition(b.counters.Get(), D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            b.list->ResourceBarrier(1, &back);
            b.slotHasCounters[slot] = true;
            b.slotCounterGeneration[slot] = g_orientationGeneration.load();
        }
        StageMark("passes after the liquid");
        CHECK(b.list->Close());
        ID3D12CommandList* lists[] = {b.list.Get()};
        b.queue->ExecuteCommandLists(1, lists);
        StageMark("submit");

        // D3D12 -> D3D11: Unity's commands after this event (the composite, drawing the previews) wait for the trace
        const UINT64 traced = ++b.fenceValue;
        CHECK(b.queue->Signal(b.fence12.Get(), traced));
        b.slotFence[slot] = traced;
        b.slotHasTiming[slot] = true;
        if (FrameNote* note = CurrentFrameNote())
        {
            note->fence = traced;
            note->marks = g_traceMarks;
            note->tlas = b.tlas->GetGPUVirtualAddress();
            note->cpuMs = NowMs() - note->at;
            note->lights = static_cast<UINT>(constants.roomParams[0] + 0.5f);
        }
        UpscaleTraceSubmitted(traced); // 2026-11-11: a frame late, the output's fence
        for (uint64_t key : b.ommReadbacks) // 0.9.78: mapped once this frame is done
        {
            auto copy = b.alphaTextures.find(key);
            if (copy != b.alphaTextures.end() && copy->second.readback)
                copy->second.readbackFence = traced;
        }
        b.ommReadbacks.clear();
        for (auto& resource : b.pendingGarbage)
            b.garbage.emplace_back(traced, std::move(resource));
        b.pendingGarbage.clear();
        for (const auto& given : b.pendingSlots)
            b.slotGarbage.emplace_back(traced, given);
        b.pendingSlots.clear();
        if (!g_skipTraceWait.load())
            CHECK(b.ctx11->Wait(b.fence11.Get(), traced));

        if (shadows)
        {
            g_lastTracedFrame = work.frame;
            g_shadowTraces++;
        }
        if (occlusion)
        {
            g_aoTraces++;
            g_lastAOFrame = work.frame;
            if (constants.giParams[0] > 0.5f)
                g_giTraces++;
            // this frame's camera is the next frame's history camera
            b.prevValid = haveViewProj;
            b.prevOrientation = orientation;
            if (haveViewProj)
            {
                memcpy(b.prevViewProj, viewProj, sizeof(viewProj));
                for (int i = 0; i < 3; i++)
                    b.prevCameraPos[i] = scene.camera.position[i];
                b.prevJitter[0] = scene.camera.jitter[0]; // 2026-11-13
                b.prevJitter[1] = scene.camera.jitter[1];
            }
            b.aoFrame++;
        }
        b.frameIndex++;
        g_frames++;
        EvictAlphaTextures(b);
        return true;
    }

    // preview / badge only (no camera frame): the current scene and camera
    bool Frame(Bridge& b)
    {
        Snapshot scene;
        {
            std::lock_guard<std::mutex> lock(g_sceneMutex);
            scene.meshes.assign(g_scene.begin(), g_scene.end());
            scene.camera = g_camera;
            scene.palettes = g_palettes;
        }
        FrameWork work;
        return RunFrame(b, scene, work);
    }

    // a camera frame: the committed snapshot of that frame, the depth copy, the shadow mask
    bool Trace(Bridge& b, int frame)
    {
        if (const float delay = g_debugTraceDelayMs.load(); delay > 0.0f)
        {
            const double until = NowMs() + delay;
            while (NowMs() < until)
                YieldProcessor();
        }
        // 2026-12-11 (the keep-path hang, a measurement): every screen target, history and reservoir made afresh, as a resize does
        if (g_rebuildScreenTargets.exchange(false))
        {
            b.depthWidth = 0;
            Log("screen targets, histories and reservoirs made afresh (RTB_RebuildScreenTargets)");
        }
        if (!EnsureDepthResources(b))
            return false;
        StageMark("depth");
        EnsureCharacterSmoothness(b); // stage 2 (the skin line)
        StageMark("smoothness");
        Snapshot scene;
        {
            std::lock_guard<std::mutex> lock(g_sceneMutex);
            const Snapshot& committed = g_snapshots[static_cast<unsigned>(frame) % SnapshotRing];
            if (committed.frame == frame)
                scene = committed;
            else
            {
                // not committed (should not happen): the latest scene, no shadows rather than misplaced ones
                scene.meshes.assign(g_scene.begin(), g_scene.end());
                scene.camera = g_camera;
                scene.camera.valid = false;
                scene.palettes = g_palettes;
            }
        }
        FrameWork work;
        work.snapshot = &scene;
        work.shadows = true;
        work.frame = frame;
        return RunFrame(b, scene, work);
    }

    // merge the shadow mask traced for this frame into Unity's screen-space shadow mask (the bound render target)
    bool Composite(Bridge& b, int frame)
    {
        const int mode = g_compositeMode.load();
        if (mode != 2 && (!b.maskSrv || g_lastTracedFrame.load() != frame))
            return true;
        ComPtr<ID3D11RenderTargetView> target;
        b.ctx11->OMGetRenderTargets(1, &target, nullptr);
        if (!target)
        {
            if (!g_compositeTargetLogged.exchange(true))
                Log("composite: no render target bound at the light's AfterScreenspaceMask");
            return true;
        }
        ComPtr<ID3D11Resource> targetResource;
        target->GetResource(&targetResource);
        ComPtr<ID3D11Texture2D> targetTexture;
        if (FAILED(targetResource.As(&targetTexture)))
            return true;
        D3D11_TEXTURE2D_DESC targetDesc = {};
        targetTexture->GetDesc(&targetDesc);
        if (!g_compositeTargetLogged.exchange(true))
            Log("composite target (Unity's shadow mask): %ux%u, format %d, %u samples", targetDesc.Width, targetDesc.Height,
                static_cast<int>(targetDesc.Format), targetDesc.SampleDesc.Count);
        if (mode == 2)
        {
            // no shadows for the key light at all: the mask fully lit
            const float lit[4] = {1.0f, 1.0f, 1.0f, 1.0f};
            b.ctx11->ClearRenderTargetView(target.Get(), lit);
            g_composites++;
            return true;
        }
        const float scale[4] = {static_cast<float>(b.depthWidth) / static_cast<float>(targetDesc.Width),
                                static_cast<float>(b.depthHeight) / static_cast<float>(targetDesc.Height), 0.0f, 0.0f};

        ComPtr<ID3DDeviceContextState> unityState;
        b.ctx11v1->SwapDeviceContextState(b.compositeState.Get(), &unityState);
        b.ctx11->UpdateSubresource(b.compositeConstants.Get(), 0, nullptr, scale, 0, 0);
        ID3D11RenderTargetView* targets[] = {target.Get()};
        b.ctx11->OMSetRenderTargets(1, targets, nullptr);
        D3D11_VIEWPORT viewport = {0.0f, 0.0f, static_cast<float>(targetDesc.Width), static_cast<float>(targetDesc.Height), 0.0f, 1.0f};
        b.ctx11->RSSetViewports(1, &viewport);
        b.ctx11->RSSetState(b.raster.Get());
        b.ctx11->OMSetDepthStencilState(b.noDepth.Get(), 0);
        b.ctx11->OMSetBlendState(mode == 1 ? b.blendReplace.Get() : b.blendMin.Get(), nullptr, 0xFFFFFFFFu);
        b.ctx11->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        b.ctx11->IASetInputLayout(nullptr);
        b.ctx11->VSSetShader(b.compositeVs.Get(), nullptr, 0);
        b.ctx11->PSSetShader(b.compositePs.Get(), nullptr, 0);
        ID3D11ShaderResourceView* views[] = {b.maskSrv.Get()};
        b.ctx11->PSSetShaderResources(0, 1, views);
        ID3D11Buffer* buffers[] = {b.compositeConstants.Get()};
        b.ctx11->PSSetConstantBuffers(0, 1, buffers);
        b.ctx11->Draw(3, 0);
        ID3D11ShaderResourceView* none[] = {nullptr};
        b.ctx11->PSSetShaderResources(0, 1, none);
        b.ctx11v1->SwapDeviceContextState(unityState.Get(), nullptr);
        g_composites++;
        return true;
    }

    // 0.6.3: the room's occlusion into the camera's image (the bound render target at BeforeForwardAlpha: the room and the
    // characters are drawn, transparent things not yet). Characters already have theirs in their shaders: the texture is
    // 1 there. Same row order as the shadow mask: texel (x, y) at pixel (x, y) * scale.
    bool RoomComposite(Bridge& b, int frame)
    {
        const float strength = g_roomAOStrength.load(), shadowStrength = g_roomShadowStrength.load();
        if ((strength <= 0.0f && shadowStrength <= 0.0f) || !b.roomAoSrv || g_lastAOFrame.load() != frame)
            return true;
        ComPtr<ID3D11RenderTargetView> target;
        b.ctx11->OMGetRenderTargets(1, &target, nullptr);
        if (!target)
            return true;
        ComPtr<ID3D11Resource> targetResource;
        target->GetResource(&targetResource);
        ComPtr<ID3D11Texture2D> targetTexture;
        if (FAILED(targetResource.As(&targetTexture)))
            return true;
        D3D11_TEXTURE2D_DESC targetDesc = {};
        targetTexture->GetDesc(&targetDesc);
        if (!g_roomTargetLogged.exchange(true))
            Log("room occlusion target (the camera's image): %ux%u, format %d, %u samples", targetDesc.Width, targetDesc.Height,
                static_cast<int>(targetDesc.Format), targetDesc.SampleDesc.Count);
        const float params[4] = {static_cast<float>(b.aoWidth) / static_cast<float>(targetDesc.Width),
                                 static_cast<float>(b.aoHeight) / static_cast<float>(targetDesc.Height), strength, shadowStrength};
        ComPtr<ID3DDeviceContextState> unityState;
        b.ctx11v1->SwapDeviceContextState(b.compositeState.Get(), &unityState);
        b.ctx11->UpdateSubresource(b.compositeConstants.Get(), 0, nullptr, params, 0, 0);
        ID3D11RenderTargetView* targets[] = {target.Get()};
        b.ctx11->OMSetRenderTargets(1, targets, nullptr);
        D3D11_VIEWPORT viewport = {0.0f, 0.0f, static_cast<float>(targetDesc.Width), static_cast<float>(targetDesc.Height), 0.0f, 1.0f};
        b.ctx11->RSSetViewports(1, &viewport);
        b.ctx11->RSSetState(b.raster.Get());
        b.ctx11->OMSetDepthStencilState(b.noDepth.Get(), 0);
        b.ctx11->OMSetBlendState(b.blendMultiply.Get(), nullptr, 0xFFFFFFFFu);
        b.ctx11->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        b.ctx11->IASetInputLayout(nullptr);
        b.ctx11->VSSetShader(b.compositeVs.Get(), nullptr, 0);
        b.ctx11->PSSetShader(b.roomAoPs.Get(), nullptr, 0);
        ID3D11ShaderResourceView* views[] = {b.roomAoSrv.Get()};
        b.ctx11->PSSetShaderResources(0, 1, views);
        ID3D11SamplerState* samplers[] = {b.linearSampler.Get()};
        b.ctx11->PSSetSamplers(0, 1, samplers);
        ID3D11Buffer* buffers[] = {b.compositeConstants.Get()};
        b.ctx11->PSSetConstantBuffers(0, 1, buffers);
        b.ctx11->Draw(3, 0);
        ID3D11ShaderResourceView* none[] = {nullptr};
        b.ctx11->PSSetShaderResources(0, 1, none);
        b.ctx11v1->SwapDeviceContextState(unityState.Get(), nullptr);
        g_roomComposites++;
        return true;
    }

    // ---- 0.6.3: meshes Unity keeps only on the GPU (not readable: most of the room's), read back once on the render thread

    float HalfToFloat(uint16_t h)
    {
        const uint32_t sign = static_cast<uint32_t>(h & 0x8000u) << 16;
        uint32_t exponent = (h >> 10) & 0x1Fu, mantissa = h & 0x3FFu, bits;
        if (exponent == 0)
        {
            if (mantissa == 0)
                bits = sign;
            else
            {
                exponent = 127 - 15 + 1;
                while ((mantissa & 0x400u) == 0)
                {
                    mantissa <<= 1;
                    exponent--;
                }
                bits = sign | (exponent << 23) | ((mantissa & 0x3FFu) << 13);
            }
        }
        else if (exponent == 31)
            bits = sign | 0x7F800000u | (mantissa << 13);
        else
            bits = sign | ((exponent + 127 - 15) << 23) | (mantissa << 13);
        float f;
        memcpy(&f, &bits, sizeof(f));
        return f;
    }

    // 0.10.71: a buffer copied into a new staging buffer (read later with TryReadStaging, without waiting)
    bool IssueStaging(Bridge& b, ID3D11Buffer* buffer, ComPtr<ID3D11Buffer>& copy)
    {
        if (!buffer)
            return false;
        D3D11_BUFFER_DESC desc = {};
        buffer->GetDesc(&desc);
        D3D11_BUFFER_DESC staging = {};
        staging.ByteWidth = desc.ByteWidth;
        staging.Usage = D3D11_USAGE_STAGING;
        staging.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        if (FAILED(b.dev11->CreateBuffer(&staging, nullptr, &copy)))
            return false;
        b.ctx11->CopyResource(copy.Get(), buffer);
        return true;
    }

    // 1 read, 0 the copy is not done yet (try again next frame), -1 failed
    int TryReadStaging(Bridge& b, ID3D11Buffer* copy, std::vector<uint8_t>& out)
    {
        D3D11_BUFFER_DESC desc = {};
        copy->GetDesc(&desc);
        D3D11_MAPPED_SUBRESOURCE mapped = {};
        const HRESULT hr = b.ctx11->Map(copy, 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &mapped);
        if (hr == DXGI_ERROR_WAS_STILL_DRAWING)
            return 0;
        if (FAILED(hr))
            return -1;
        out.assign(static_cast<const uint8_t*>(mapped.pData), static_cast<const uint8_t*>(mapped.pData) + desc.ByteWidth);
        b.ctx11->Unmap(copy, 0);
        return 1;
    }

    // 0.10.71: from the bytes read back (uvBytes: uv0, uv1; empty = none)
    bool ReadGpuMesh(const GpuMeshRead& r, const std::vector<uint8_t>& vertexBytes, const std::vector<uint8_t>& indexBytes,
                     const std::vector<uint8_t>* uvBytesOf, SceneMesh& mesh, bool* implausible = nullptr)
    {
        const size_t positionSize = r.positionFormat == 1 ? 6 : 12;
        if (static_cast<size_t>(r.vertexCount - 1) * r.stride + r.positionOffset + positionSize > vertexBytes.size())
            return false;
        auto positions = std::make_shared<std::vector<float>>(static_cast<size_t>(r.vertexCount) * 3);
        for (UINT v = 0; v < r.vertexCount; v++)
        {
            const uint8_t* p = vertexBytes.data() + static_cast<size_t>(v) * r.stride + r.positionOffset;
            for (int c = 0; c < 3; c++)
            {
                float value;
                if (r.positionFormat == 1)
                {
                    uint16_t h;
                    memcpy(&h, p + c * 2, 2);
                    value = HalfToFloat(h);
                }
                else
                    memcpy(&value, p + c * 4, 4);
                (*positions)[static_cast<size_t>(v) * 3 + c] = std::isfinite(value) ? value : 0.0f;
                // 2026-11-12 (the studio's GPU hangs): positions beyond 100 km of the mesh's own origin are no mesh but
                // memory read before it held one (a studio item's buffer copied before its asset finished uploading, or
                // already given to another): a tree built from them has triangles across the whole scene, every ray
                // tests them all, and a frame's first rays ran past 2 s (the device lost at every second studio scene).
                // NaNs were cleared above already, these huge finite ones were not. Read again later (the caller)
                if (!(std::fabs(value) < 1.0e5f))
                {
                    if (implausible)
                        *implausible = true;
                    return false;
                }
            }
        }
        auto indices = std::make_shared<std::vector<uint32_t>>();
        const size_t indexSize = r.index32 ? 4 : 2;
        uint32_t maxIndex = 0;
        for (size_t s = 0; s < r.starts.size(); s++)
        {
            const size_t count = r.counts[s] / 3 * 3;
            if ((static_cast<size_t>(r.starts[s]) + count) * indexSize > indexBytes.size())
                return false;
            for (size_t i = 0; i < count; i++)
            {
                uint32_t index;
                if (r.index32)
                    memcpy(&index, indexBytes.data() + (r.starts[s] + i) * 4, 4);
                else
                {
                    uint16_t narrow;
                    memcpy(&narrow, indexBytes.data() + (r.starts[s] + i) * 2, 2);
                    index = narrow;
                }
                const int64_t value = static_cast<int64_t>(index) + r.bases[s];
                if (value < 0 || value >= static_cast<int64_t>(r.vertexCount))
                    return false;
                indices->push_back(static_cast<uint32_t>(value));
                maxIndex = std::max(maxIndex, static_cast<uint32_t>(value));
            }
        }
        if (indices->size() < 3 || indices->size() > MaxIndices)
            return false;
        // 0.6.6: uv0 / uv1 (float2 or half2) and the submeshes with their materials, for what rays see of the room
        for (int c = 0; c < 2; c++)
        {
            if (r.uvFormats[c] < 0 || !r.uvBuffers[c] || !uvBytesOf || uvBytesOf[c].empty())
                continue;
            const std::vector<uint8_t>& uvBytes = uvBytesOf[c];
            const size_t uvSize = r.uvFormats[c] == 1 ? 4 : 8;
            if (static_cast<size_t>(r.vertexCount - 1) * r.uvStrides[c] + r.uvOffsets[c] + uvSize > uvBytes.size())
                continue;
            auto uv = std::make_shared<std::vector<float>>(static_cast<size_t>(r.vertexCount) * 2);
            for (UINT v = 0; v < r.vertexCount; v++)
            {
                const uint8_t* q = uvBytes.data() + static_cast<size_t>(v) * r.uvStrides[c] + r.uvOffsets[c];
                for (int k = 0; k < 2; k++)
                {
                    float value;
                    if (r.uvFormats[c] == 1)
                    {
                        uint16_t h;
                        memcpy(&h, q + k * 2, 2);
                        value = HalfToFloat(h);
                    }
                    else
                        memcpy(&value, q + k * 4, 4);
                    (*uv)[static_cast<size_t>(v) * 2 + k] = std::isfinite(value) ? value : 0.0f;
                }
            }
            (c == 0 ? mesh.uvs : mesh.uv1s) = std::move(uv);
        }
        if (!r.materials.empty())
        {
            auto surfaces = std::make_shared<std::vector<Surface>>();
            uint32_t first = 0;
            for (size_t i = 0; i < r.counts.size() && i < r.materials.size(); i++)
            {
                const uint32_t count = r.counts[i] / 3 * 3;
                if (count >= 3)
                {
                    Surface surface;
                    surface.firstIndex = first;
                    surface.indexCount = count;
                    surface.material = r.materials[i];
                    surfaces->push_back(surface);
                }
                first += count;
            }
            if (!surfaces->empty() && surfaces->size() <= static_cast<size_t>(MaxSurfaces))
                mesh.surfaces = std::move(surfaces);
        }
        mesh.vertices = std::move(positions);
        mesh.indices = std::move(indices);
        mesh.maxIndex = maxIndex;
        return true;
    }

    // 0.10.71: a mesh read in two steps so the render thread never waits for the GPU: its buffers are copied into staging
    // ones (up to 24 meshes a frame, 96 in flight) and read in a later frame once the copies are done. Each read used to wait
    // for everything the GPU had queued, up to 24 times a frame while a map came in.
    void CommitGpuMesh(const GpuMeshRead& r, SceneMesh& read);

    void ProcessGpuMeshReads(Bridge& b)
    {
        // the finished ones first (in the order asked)
        std::vector<GpuReadInFlight> still;
        for (GpuReadInFlight& f : b.readsInFlight)
        {
            bool waiting = false, failed = false;
            for (int k = 0; k < 4; k++)
            {
                if (!f.staging[k] || f.got[k])
                    continue;
                const int result = TryReadStaging(b, f.staging[k].Get(), f.bytes[k]);
                if (result == 0)
                    waiting = true;
                else if (result < 0)
                {
                    if (k < 2)
                        failed = true; // positions or indices: no mesh
                    else
                        f.staging[k].Reset(); // a UV set: the mesh without it
                }
                else
                    f.got[k] = true;
            }
            if (waiting && !failed)
            {
                still.push_back(std::move(f));
                continue;
            }
            SceneMesh read;
            bool implausible = false;
            if (failed || !ReadGpuMesh(f.request, f.bytes[0], f.bytes[1], &f.bytes[2], read, &implausible))
            {
                // 2026-11-12: positions that were no mesh: copied again a few frames later (its asset still uploading),
                // up to 5 times; never built into a tree
                if (implausible)
                {
                    g_gpuReadsImplausible++;
                    if (f.request.retries < 5)
                    {
                        GpuMeshRead again = f.request;
                        again.retries++;
                        again.notBefore = static_cast<uint64_t>(b.frameIndex) + 30u * static_cast<uint64_t>(again.retries);
                        std::lock_guard<std::mutex> lock(g_gpuReadMutex);
                        g_gpuReads.push_back(std::move(again));
                        continue;
                    }
                }
                g_gpuReadsFailed++;
                continue;
            }
            CommitGpuMesh(f.request, read);
        }
        b.readsInFlight.swap(still);
        // new ones: their copies issued
        std::vector<GpuMeshRead> work;
        {
            std::lock_guard<std::mutex> lock(g_gpuReadMutex);
            const size_t room = b.readsInFlight.size() < 96 ? 96 - b.readsInFlight.size() : 0;
            const size_t n = std::min<size_t>(24, room);
            // in the order asked; one read again after implausible positions waits for its frame (notBefore)
            std::vector<GpuMeshRead> later;
            for (GpuMeshRead& r : g_gpuReads)
            {
                if (work.size() < n && r.notBefore <= static_cast<uint64_t>(b.frameIndex))
                    work.push_back(std::move(r));
                else
                    later.push_back(std::move(r));
            }
            g_gpuReads.swap(later);
        }
        for (GpuMeshRead& r : work)
        {
            GpuReadInFlight f;
            f.request = std::move(r);
            if (!IssueStaging(b, f.request.vertices.Get(), f.staging[0]) || !IssueStaging(b, f.request.indices.Get(), f.staging[1]))
            {
                g_gpuReadsFailed++;
                continue;
            }
            for (int c = 0; c < 2; c++)
                if (f.request.uvFormats[c] >= 0 && f.request.uvBuffers[c] && !IssueStaging(b, f.request.uvBuffers[c].Get(), f.staging[2 + c]))
                    f.staging[2 + c].Reset();
            b.readsInFlight.push_back(std::move(f));
        }
        g_readsInFlight = static_cast<int>(b.readsInFlight.size());
        // 2026-11-13: the whole-buffer reads for C# (RTB_ReadBufferBegin): the copies done read, then up to 16 new copies issued
        std::lock_guard<std::mutex> lock(g_rawReadMutex);
        int issued = 0;
        for (auto& e : g_rawReads)
        {
            RawBufferRead& r = e.second;
            if (r.state == 1)
            {
                const int result = TryReadStaging(b, r.staging.Get(), r.bytes);
                if (result != 0)
                {
                    r.state = result > 0 ? 2 : -1;
                    r.staging.Reset();
                }
            }
            else if (r.state == 0 && issued < 16)
            {
                r.state = IssueStaging(b, r.buffer.Get(), r.staging) ? 1 : -1;
                r.buffer.Reset();
                issued++;
            }
        }
    }

    // the read mesh into the scene, unless the mesh was removed or a newer read of it was asked for meanwhile
    void CommitGpuMesh(const GpuMeshRead& r, SceneMesh& read)
    {
        {
            std::lock_guard<std::mutex> lock(g_gpuReadMutex);
            auto latest = g_gpuReadLatest.find(r.id);
            if (latest != g_gpuReadLatest.end() && latest->second != r.sequence)
                return;
            if (latest != g_gpuReadLatest.end())
                g_gpuReadLatest.erase(latest);
        }
        {
            std::lock_guard<std::mutex> lock(g_sceneMutex);
            if (g_gpuReadCancelled.count(r.id) != 0)
                return;
            SceneMesh& mesh = g_scene[r.id];
            mesh.vertices = std::move(read.vertices);
            mesh.indices = std::move(read.indices);
            mesh.maxIndex = read.maxIndex;
            mesh.vertexVersion++;
            mesh.indexVersion++;
            if (read.uvs)
            {
                mesh.uvs = std::move(read.uvs);
                mesh.uvVersion++;
            }
            if (read.uv1s)
            {
                mesh.uv1s = std::move(read.uv1s);
                mesh.uv1Version++;
            }
            if (read.surfaces)
                mesh.surfaces = std::move(read.surfaces);
            if (!IsRoomMask(mesh.mask)) // 0.8.1: the kind the C# side already gave it
                mesh.mask = MaskRoom;
            memcpy(mesh.transform, r.transform, sizeof(mesh.transform));
            g_gpuReadsDone++;
        }
    }

    void ResetUnityTimers(); // 0.10.70, below

    void LogDeviceRemoved(Bridge& b);                      // below
    void GuardedHangDump(Bridge* b, const char* what);     // HangDump.h
    bool g_lossDumped = false; // 2026-12-12: the running bridge's loss already logged and dumped by Stop

    void Shutdown()
    {
        if (!g_bridge)
            return;
        Bridge& b = *g_bridge;
        // 2026-12-12 (a studio scene change under a full card: the GPU hung on a fresh bridge's third submission, found only here).
        // Before, this path wrote no word of it, let go of everything the GPU might still be using, and kept Streamline up with
        // the dead device: every start after it got that device back (33 tries, 0x887A0006) and the rays never returned
        {
            char value[8] = {}; // a test run's loss at the bridge's stop (the recovery's test)
            static bool injected = false;
            if (!injected && GetEnvironmentVariableA("KKSRT_TEST_LOSS_AT_STOP", value, sizeof(value)) > 0 && value[0] == '1' && b.frameIndex > 60)
            {
                injected = true;
                ComPtr<ID3D12Device5> device5;
                if (SUCCEEDED(b.dev12.As(&device5)))
                {
                    Log("KKSRT_TEST_LOSS_AT_STOP: the device removed on purpose");
                    device5->RemoveDevice();
                }
            }
        }
        bool lost = false;
        if (b.fenceValue != 0 && !WaitForFence(b, b.fenceValue))
        {
            // slow or hung? Windows decides within a few seconds; a GPU that gets there after all stops as always
            const double asked = NowMs();
            while (NowMs() - asked < 6000.0 && !DeviceRemoved(b.dev12.Get()) && b.fence12->GetCompletedValue() < b.fenceValue)
                Sleep(20);
            lost = DeviceRemoved(b.dev12.Get()) || b.fence12->GetCompletedValue() < b.fenceValue;
            Log("the bridge's stop: the GPU %s after %.1f s more", lost ? "is lost" : "got there", (NowMs() - asked) / 1000.0);
        }
        lost = lost || DeviceRemoved(b.dev12.Get());
        if (lost)
        {
            if (!g_lossDumped) // Stop has not written it already
            {
                LogDeviceRemoved(b);
                GuardedHangDump(&b, "the bridge's stop");
            }
            ReleaseWaiters(b);
        }
        g_lossDumped = false;
        g_outputSrv = nullptr;
        g_badgeSrv = nullptr;
        g_aoSrv = nullptr;
        g_aoWidth = g_aoHeight = 0;
        g_giSrv = nullptr;
        g_giWidth = g_giHeight = 0;
        g_reflSrv = nullptr;
        g_reflWidth = g_reflHeight = 0;
        g_fogSrv = nullptr;
        g_fogWidth = g_fogHeight = 0;
        g_manySrv = nullptr;
        g_manyWidth = g_manyHeight = 0;
        g_skinTransSrv = nullptr; // stage 2
        g_skinScatterSrv = nullptr; // 2026-12-13
        g_skinScatterWidth = g_skinScatterHeight = 0;
        g_skinTransWidth = g_skinTransHeight = 0;
        g_lightMaskSrv = nullptr;
        g_lightMaskWidth = g_lightMaskHeight = 0;
        UpscaleRelease(b); // 2026-11-11: super resolution's context and textures (the GPU is done: waited above)
        const bool removed = lost;
        if (removed)
            DlssDeviceLost(); // 2026-11-13: Streamline lets the lost device go (else every new start gets it back)
        else
            DlssDeviceGone(); // 2026-11-13: DLSS's feature freed; Streamline stays up (Upscale.h)
        liquid::Destroy(); // the liquid line (the GPU is done with it: waited above)
        ResetUnityTimers(); // 0.10.70: the queries belong to Unity's device
        // 2026-12-12: the mesh reads copied but not read yet go back to the queue. They belonged to this bridge and went with it:
        // a scene change that restarted the bridge between a room's first 24 meshes and the rest lost the rest for good (the C#
        // side had sent them and sends a still mesh once) - the minshuku room traced with 24 of its 27 meshes, its lamp shade
        // among the lost, the lamp taken for a bare bulb. Only a mesh's newest read (a mesh removed, cleared or sent again since
        // has no entry or another number); and no retry waits for a frame number of this bridge (the next one counts from 0)
        {
            std::lock_guard<std::mutex> lock(g_gpuReadMutex);
            std::vector<GpuMeshRead> again;
            for (GpuReadInFlight& f : b.readsInFlight)
            {
                auto latest = g_gpuReadLatest.find(f.request.id);
                if (latest != g_gpuReadLatest.end() && latest->second == f.request.sequence)
                    again.push_back(std::move(f.request));
            }
            if (!again.empty())
                Log("Room meshes: %zu reads under way at the shutdown asked again", again.size());
            for (GpuMeshRead& r : g_gpuReads)
                again.push_back(std::move(r));
            for (GpuMeshRead& r : again)
                r.notBefore = 0;
            g_gpuReads.swap(again);
            g_readsInFlight = 0;
        }
        g_bridge.reset();
        if (removed && g_keptDevice)
        {
            g_keptDevice.Reset(); // a removed device is no use to the next start (CreateDevices makes a new one)
            Log("D3D12 device: removed, let go; the next start makes a new one (DLSS stays off on it this session)");
        }
        Log("shut down");
    }

    // 0.8.8: why the GPU took the device away, and where (DRED: the unfinished command lists' operations around the one that
    // did not finish, the page fault's address and what was there)
    void LogDeviceRemoved(Bridge& b)
    {
        if (!b.dev12)
            return;
        const HRESULT reason = b.dev12->GetDeviceRemovedReason();
        if (reason == S_OK)
            return;
        Log("D3D12 device removed, reason 0x%08X", static_cast<unsigned>(reason));
        LogTlasFrames(); // 2026-12-12
        // 2026-11-13 (the live test: five DXGI_ERROR_DEVICE_HUNG in about 40 minutes, every one stopped on a DispatchRays with
        // no page fault, each within about ten seconds of a scene load or the characters coming in). The trace usually cost
        // 3 - 19 ms in the 30-second samples, but it reached 104 - 123 ms at 12:27:19 - 24 (shadows 47 - 51 ms), so "it only
        // ever costs milliseconds" is not established. The memory state at the loss is logged here because it is cheap to
        // have, not because it has been shown to cause these: the card's own budget was far from full at four of the five.
        // Note what it cannot show: allocations the OS evicts are counted in neither segment below
        {
            std::lock_guard<std::mutex> lock(g_memoryMutex);
            DXGI_QUERY_VIDEO_MEMORY_INFO local = {}, nonLocal = {};
            if (g_memoryAdapter && SUCCEEDED(g_memoryAdapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &local)) &&
                SUCCEEDED(g_memoryAdapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_NON_LOCAL, &nonLocal)))
                Log("video memory as the device went: this process holds %.2f GB on the card of a %.2f GB budget (%s), and "
                    "%.2f GB in system memory of %.2f GB. The budget is what the driver leaves this process while everything "
                    "else on the card takes its share",
                    local.CurrentUsage / 1073741824.0, local.Budget / 1073741824.0,
                    local.CurrentUsage > local.Budget ? "OVER the budget: the OS may be demoting this process's allocations" : "within it",
                    nonLocal.CurrentUsage / 1073741824.0, nonLocal.Budget / 1073741824.0);
        }
        ComPtr<ID3D12DeviceRemovedExtendedData> dred;
        if (FAILED(b.dev12.As(&dred)))
            return;
        D3D12_DRED_AUTO_BREADCRUMBS_OUTPUT crumbs = {};
        if (SUCCEEDED(dred->GetAutoBreadcrumbsOutput(&crumbs)))
            for (const D3D12_AUTO_BREADCRUMB_NODE* node = crumbs.pHeadAutoBreadcrumbNode; node; node = node->pNext)
            {
                const UINT done = node->pLastBreadcrumbValue ? *node->pLastBreadcrumbValue : 0;
                if (done >= node->BreadcrumbCount)
                    continue;
                Log("DRED: command list '%s': %u of %u operations done", node->pCommandListDebugNameA ? node->pCommandListDebugNameA : "?", done,
                    node->BreadcrumbCount);
                // 0.9.3: the operations in one line (15 barrier, 31 acceleration structure build, 34 DispatchRays, 6 Dispatch,
                // 7 buffer copy, 9 resource copy, 46 list begin); [n] marks the one not finished.
                // 2026-11-13 (the live hang at op 277 of 544: only the first 96 were printed, so the op itself was never seen):
                // a window of 40 around the unfinished one (the list's start when it is near), and how many of each kind the
                // list holds before it and in all
                const UINT from = done > 20 ? done - 20 : 0;
                const UINT to = std::min<UINT>(node->BreadcrumbCount, from + 40);
                std::string ops;
                if (from > 0)
                {
                    char head[32];
                    snprintf(head, sizeof(head), "(ops %u - %u) ", from + 1, to);
                    ops += head;
                }
                for (UINT i = from; i < to; i++)
                {
                    char item[24];
                    snprintf(item, sizeof(item), i == done ? "[%d] " : "%d ", static_cast<int>(node->pCommandHistory[i]));
                    ops += item;
                }
                if (to < node->BreadcrumbCount)
                    ops += "...";
                Log("DRED:   operations: %s", ops.c_str());
                std::map<int, std::pair<UINT, UINT>> kinds; // op -> (before the unfinished one, in all)
                for (UINT i = 0; i < node->BreadcrumbCount; i++)
                {
                    std::pair<UINT, UINT>& k = kinds[static_cast<int>(node->pCommandHistory[i])];
                    if (i < done)
                        k.first++;
                    k.second++;
                }
                std::string counts;
                for (const auto& k : kinds)
                {
                    char item[40];
                    snprintf(item, sizeof(item), "%d: %u/%u  ", k.first, k.second.first, k.second.second);
                    counts += item;
                }
                Log("DRED:   kinds (op: done before it / in the list): %s", counts.c_str());
                // 2026-11-13: the opcode it stopped on, named. Only the ray dispatches are named (g_passOrder), and only
                // for the last frame recorded - if the list that hung is an older one the name is wrong, so the count of
                // dispatches in the list is printed beside it: they must agree for the name to mean anything
                if (done < node->BreadcrumbCount && node->pCommandHistory[done] == D3D12_AUTO_BREADCRUMB_OP_DISPATCHRAYS)
                {
                    size_t nth = 0, total = 0;
                    for (UINT i = 0; i < node->BreadcrumbCount; i++)
                        if (node->pCommandHistory[i] == D3D12_AUTO_BREADCRUMB_OP_DISPATCHRAYS)
                        {
                            if (i < done)
                                nth++;
                            total++;
                        }
                    int age = -1;
                    bool sameCount = false;
                    const std::vector<const char*>* order = PassOrderFor(total, age, sameCount);
                    if (!order)
                        Log("DRED:   it stopped on ray dispatch %zu of %zu in that list; no frame recorded since the start "
                            "had any dispatches, so it has no name", nth + 1, total);
                    else
                        Log("DRED:   it stopped on ray dispatch %zu of %zu in that list; %s (%zu dispatches)%s its %zu was '%s'",
                            nth + 1, total,
                            age == 0 ? "the last frame recorded" : "a frame recorded before the last",
                            order->size(),
                            sameCount ? ", the same count: probably the same passes, and"
                                      : ", the counts differ (that frame enabled other passes, the name is a guess):",
                            nth + 1, nth < order->size() ? (*order)[nth] : "past its end");
                }
            }
        D3D12_DRED_PAGE_FAULT_OUTPUT fault = {};
        if (SUCCEEDED(dred->GetPageFaultAllocationOutput(&fault)) && fault.PageFaultVA != 0)
        {
            Log("DRED: page fault at 0x%llX", static_cast<unsigned long long>(fault.PageFaultVA));
            int n = 0;
            for (const D3D12_DRED_ALLOCATION_NODE* node = fault.pHeadExistingAllocationNode; node && n < 6; node = node->pNext, n++)
                Log("DRED:   there now: %s (type %d)", node->ObjectNameA ? node->ObjectNameA : "unnamed", static_cast<int>(node->AllocationType));
            n = 0;
            for (const D3D12_DRED_ALLOCATION_NODE* node = fault.pHeadRecentFreedAllocationNode; node && n < 6; node = node->pNext, n++)
                Log("DRED:   freed there recently: %s (type %d)", node->ObjectNameA ? node->ObjectNameA : "unnamed",
                    static_cast<int>(node->AllocationType));
        }
        // 2026-11-12: what entered the top level last (the hangs came at a frame's first rays after a scene came in)
        std::lock_guard<std::mutex> lock(g_enteredMutex);
        std::string list;
        const size_t from = g_entered.size() > 48 ? g_entered.size() - 48 : 0;
        for (size_t i = from; i < g_entered.size(); i++)
        {
            char item[64];
            snprintf(item, sizeof(item), "%d(%u tri, f%u, fr%u) ", g_entered[i].id, g_entered[i].triangles, g_entered[i].flags, g_entered[i].frame);
            list += item;
        }
        Log("entered the top level last (id, triangles, flags 1 room 2 skinned 4 cut-out 8 lets light through 16 micromaps, frame; "
            "this frame %u): %s", b.frameIndex, list.c_str());
    }

#include "HangDump.h" // 2026-12-12: the hang's dump, written here before anything is let go

    void Stop(const char* what)
    {
        if (g_bridge)
        {
            LogDeviceRemoved(*g_bridge);
            GuardedHangDump(g_bridge.get(), what);
            g_lossDumped = true;
        }
        // 2026-11-13 (FailureKind): only reached from a running bridge's events
        g_failureKind = g_bridge && DeviceRemoved(g_bridge->dev12.Get()) ? FailDeviceLost : FailRunning;
        g_state = StateFailed;
        if (g_bridge)
            ReleaseWaiters(*g_bridge);
        Log("%s failed: the bridge stopped (the game keeps running)", what);
    }

    // ---- 0.10.70: the GPU time of Unity's own work (the skin line's suggestion, 2026-11-02: Unity 2019.4 has no GPU timing per
    // command buffer). Command-buffer events in pairs, EventUnityTimerBase + 2 x slot = begin, + 1 = end, put D3D11 timestamps on
    // Unity's immediate context, each pair inside its own timestamp-disjoint query; four pairs per slot in flight, read a few
    // frames later without waiting (a slot whose next pair is still in flight skips that measurement). A pair also counts any time
    // the D3D11 queue waits between its two events (the shadow composite waits for the trace's fence).
    constexpr int UnityTimerSlots = 16;
    constexpr int UnityTimerRing = 4;
    constexpr int EventUnityTimerBase = 64; // 64 .. 95

    struct UnityTimerPair
    {
        ComPtr<ID3D11Query> disjoint, begin, end;
        int state = 0; // 0 free, 1 begun, 2 ended (waiting for its data)
    };

    struct UnityTimers
    {
        UnityTimerPair pairs[UnityTimerSlots][UnityTimerRing];
        int next[UnityTimerSlots] = {};
        int open[UnityTimerSlots];
        const void* device = nullptr; // the device the queries were made on (not held)
        bool failed = false;
        UnityTimers()
        {
            for (int& o : open)
                o = -1;
        }
    };

    UnityTimers g_unityTimers; // render thread only
    std::mutex g_unityTimerMutex; // the results, read by the main thread
    double g_unityTimerSum[UnityTimerSlots] = {};
    int g_unityTimerCount[UnityTimerSlots] = {};

    void ResetUnityTimers()
    {
        for (auto& slot : g_unityTimers.pairs)
            for (UnityTimerPair& p : slot)
            {
                p.disjoint.Reset();
                p.begin.Reset();
                p.end.Reset();
                p.state = 0;
            }
        for (int s = 0; s < UnityTimerSlots; s++)
        {
            g_unityTimers.next[s] = 0;
            g_unityTimers.open[s] = -1;
        }
        g_unityTimers.device = nullptr;
        g_unityTimers.failed = false;
    }

    // a finished pair's time into the results (no waiting); true when the pair is free to use again
    bool CollectUnityTimer(ID3D11DeviceContext* ctx, int slot, UnityTimerPair& p)
    {
        if (p.state != 2)
            return p.state == 0;
        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT disjoint = {};
        UINT64 t0 = 0, t1 = 0;
        if (ctx->GetData(p.disjoint.Get(), &disjoint, sizeof(disjoint), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK ||
            ctx->GetData(p.begin.Get(), &t0, sizeof(t0), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK ||
            ctx->GetData(p.end.Get(), &t1, sizeof(t1), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK)
            return false;
        p.state = 0;
        if (!disjoint.Disjoint && disjoint.Frequency > 0 && t1 >= t0)
        {
            std::lock_guard<std::mutex> lock(g_unityTimerMutex);
            g_unityTimerSum[slot] += static_cast<double>(t1 - t0) * 1000.0 / static_cast<double>(disjoint.Frequency);
            g_unityTimerCount[slot]++;
        }
        return true;
    }

    void UnityTimerEvent(Bridge& b, int eventId)
    {
        UnityTimers& t = g_unityTimers;
        if (t.failed || !b.dev11 || !b.ctx11)
            return;
        if (t.device != b.dev11.Get())
        {
            ResetUnityTimers();
            t.device = b.dev11.Get();
        }
        const int index = eventId - EventUnityTimerBase;
        const int slot = index / 2;
        ID3D11DeviceContext* ctx = b.ctx11.Get();
        if ((index & 1) == 0)
        {
            if (t.open[slot] >= 0) // the last begin never got its end: close it and drop it
            {
                UnityTimerPair& stale = t.pairs[slot][t.open[slot]];
                ctx->End(stale.end.Get());
                ctx->End(stale.disjoint.Get());
                stale.state = 0;
                t.open[slot] = -1;
            }
            UnityTimerPair& p = t.pairs[slot][t.next[slot]];
            if (!CollectUnityTimer(ctx, slot, p))
                return; // still in flight: this slot skips this measurement
            if (!p.disjoint)
            {
                D3D11_QUERY_DESC disjointDesc = { D3D11_QUERY_TIMESTAMP_DISJOINT, 0 };
                D3D11_QUERY_DESC stampDesc = { D3D11_QUERY_TIMESTAMP, 0 };
                if (FAILED(b.dev11->CreateQuery(&disjointDesc, &p.disjoint)) || FAILED(b.dev11->CreateQuery(&stampDesc, &p.begin)) ||
                    FAILED(b.dev11->CreateQuery(&stampDesc, &p.end)))
                {
                    t.failed = true;
                    Log("Unity GPU timers: CreateQuery failed, the timers stay off");
                    return;
                }
            }
            ctx->Begin(p.disjoint.Get());
            ctx->End(p.begin.Get());
            p.state = 1;
            t.open[slot] = t.next[slot];
            t.next[slot] = (t.next[slot] + 1) % UnityTimerRing;
        }
        else
        {
            if (t.open[slot] < 0)
                return;
            UnityTimerPair& p = t.pairs[slot][t.open[slot]];
            ctx->End(p.end.Get());
            ctx->End(p.disjoint.Get());
            p.state = 2;
            t.open[slot] = -1;
        }
        for (UnityTimerPair& q : t.pairs[slot]) // whatever else of this slot has finished
            CollectUnityTimer(ctx, slot, q);
    }

    void StartInit();
    void StopInit();

    void HandleEvent(int eventId, int frame)
    {
        switch (eventId)
        {
        case EventInit:
            // also after a shutdown: the game can cancel a quit after Unity has told every plugin it is quitting
            if (g_state.load() != StateNone && g_state.load() != StateShutDown)
                return;
            StartInit(); // 2026-11-12: on its own thread (state "starting" until it is done)
            break;
        case EventFrame:
        case EventTrace:
        {
            // 0.10.71: the render thread's time in the event, by part (RTB_GetRenderThreadMs)
            const double started = NowMs();
            std::fill(std::begin(g_partNow), std::end(g_partNow), 0.0);
            g_eventMarks.clear();
            StageMark("start");
            if (g_state.load() == StateReady && g_bridge)
            {
                ProcessGpuMeshReads(*g_bridge);
                g_partNow[PartMeshReads] = NowMs() - started;
                StageMark("mesh reads");
            }
            if (eventId == EventFrame && g_state.load() == StateReady && g_bridge && !Frame(*g_bridge))
                Stop("frame");
            if (eventId == EventTrace && g_state.load() == StateReady && g_bridge && !Trace(*g_bridge, frame))
                Stop("trace");
            g_partNow[PartEvent] = NowMs() - started;
            // 2026-11-14 (review): at most one a second
            static double slowEventLogged = -1.0e9;
            if (g_partNow[PartEvent] > 200.0 && g_eventMarks.size() > 1 && NowMs() - slowEventLogged > 1000.0)
            {
                slowEventLogged = NowMs();
                StageMark("end");
                std::string stages;
                for (size_t i = 1; i < g_eventMarks.size(); i++)
                {
                    char item[64];
                    snprintf(item, sizeof(item), "%s %.0f, ", g_eventMarks[i].first, g_eventMarks[i].second - g_eventMarks[i - 1].second);
                    stages += item;
                }
                Log("slow render event %.0f ms (%s), by stage (ms): %s", g_partNow[PartEvent], eventId == EventTrace ? "trace" : "frame",
                    stages.c_str());
            }
            std::lock_guard<std::mutex> lock(g_partMutex);
            for (int p = 0; p < PartCount; p++)
            {
                g_partSum[p] += g_partNow[p];
                g_partMax[p] = std::max(g_partMax[p], g_partNow[p]);
            }
            g_partEvents++;
            break;
        }
        case EventRoomAO:
            if (g_state.load() == StateReady && g_bridge && !RoomComposite(*g_bridge, frame))
                Stop("room occlusion");
            break;
        case EventComposite:
            if (g_state.load() == StateReady && g_bridge && !Composite(*g_bridge, frame))
                Stop("composite");
            break;
        case EventShutdown:
            StopInit(); // 2026-11-12: a start under way stops after its current step first
            Shutdown();
            g_state = StateShutDown;
            break;
        default:
            // 0.10.70: Unity GPU timer pairs
            if (eventId >= EventUnityTimerBase && eventId < EventUnityTimerBase + 2 * UnityTimerSlots && g_state.load() == StateReady && g_bridge)
                UnityTimerEvent(*g_bridge, eventId);
            // 2026-11-11: super resolution, one ring slot of parameters per event
            else if (eventId >= EventUpscaleBase && eventId < EventUpscaleBase + UpscaleRing && g_state.load() == StateReady && g_bridge &&
                     !Upscale(*g_bridge, eventId - EventUpscaleBase))
                Stop("super resolution");
            break;
        }
    }

    // which structured exceptions the bridge swallows: all real faults (access violations in a driver, a bad pointer,
    // C++ exceptions escaping); a debugger's breakpoint / single-step still reaches the debugger
    int ExceptionFilter(DWORD code)
    {
        if (code == EXCEPTION_BREAKPOINT || code == EXCEPTION_SINGLE_STEP)
            return EXCEPTION_CONTINUE_SEARCH;
        return EXCEPTION_EXECUTE_HANDLER;
    }

    // 2026-11-13 (the log: "exception 0xC0000005 in render event 10" three times on one map with nothing to say where):
    // a render event's fault keeps where it happened - the module and offset of the instruction, and for an access
    // violation whether it read or wrote and which address - so the line can be symbolised against the build's PDB
    char g_faultWhere[192] = "";

    int ExceptionFilterWhere(EXCEPTION_POINTERS* info)
    {
        g_faultWhere[0] = 0;
        if (info && info->ExceptionRecord)
        {
            const EXCEPTION_RECORD* r = info->ExceptionRecord;
            HMODULE module = nullptr;
            char name[MAX_PATH] = "?";
            const auto address = reinterpret_cast<uintptr_t>(r->ExceptionAddress);
            if (GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                                   reinterpret_cast<LPCSTR>(r->ExceptionAddress), &module) && module)
            {
                char path[MAX_PATH] = "";
                if (GetModuleFileNameA(module, path, MAX_PATH))
                {
                    const char* slash = strrchr(path, '\\');
                    strncpy_s(name, slash ? slash + 1 : path, _TRUNCATE);
                }
            }
            const uintptr_t offset = module ? address - reinterpret_cast<uintptr_t>(module) : address;
            if (r->ExceptionCode == EXCEPTION_ACCESS_VIOLATION && r->NumberParameters >= 2)
                sprintf_s(g_faultWhere, " at %s+0x%llx (%s 0x%llx)", name, static_cast<unsigned long long>(offset),
                          r->ExceptionInformation[0] == 1 ? "writing" : r->ExceptionInformation[0] == 8 ? "executing" : "reading",
                          static_cast<unsigned long long>(r->ExceptionInformation[1]));
            else
                sprintf_s(g_faultWhere, " at %s+0x%llx", name, static_cast<unsigned long long>(offset));
        }
        return ExceptionFilter(info && info->ExceptionRecord ? info->ExceptionRecord->ExceptionCode : 0);
    }

    // 2026-11-12: Init on its own thread. No C++ objects in the guarded function (SEH)
    int InitGuarded(int* ok)
    {
        __try
        {
            *ok = Init() ? 1 : 0;
            return 0;
        }
        __except (ExceptionFilter(GetExceptionCode()))
        {
            return static_cast<int>(GetExceptionCode());
        }
    }

    DWORD WINAPI InitThread(void*)
    {
        int ok = 0;
        const int code = InitGuarded(&ok);
        if (code != 0)
            Log("exception 0x%08X while starting: the bridge stays off", static_cast<unsigned>(code));
        g_initStep = 0;
        if (!(code == 0 && ok) && g_failureKind.load() == FailNone)
            g_failureKind = FailInit; // 2026-11-13 (FailureKind): not a capability CreateDevices recognised
        if (!g_initCancel.load()) // cancelled: EventShutdown, waiting for this thread, sets the state
            g_state = code == 0 && ok ? StateReady : StateFailed;
        return 0;
    }

    void StopInit()
    {
        if (!g_initThread)
            return;
        g_initCancel = true;
        WaitForSingleObject(g_initThread, INFINITE);
        CloseHandle(g_initThread);
        g_initThread = nullptr;
        g_initCancel = false;
        g_initStep = 0;
    }

    void StartInit()
    {
        if (g_initThread)
        {
            if (WaitForSingleObject(g_initThread, 0) == WAIT_TIMEOUT)
                return; // still starting
            CloseHandle(g_initThread);
            g_initThread = nullptr;
        }
        g_initCancel = false;
        g_failureKind = FailNone; // 2026-11-13: this start's failure, if any, is its own
        g_state = StateNone;
        g_initStep = 1;
        g_initStartedMs = NowMs();
        g_initStepStartedMs = g_initStartedMs.load();
        // the start makes D3D11 objects too (shared textures, the fence, context states): only on a free-threaded D3D11 device
        // may that happen beside Unity's render thread. Unity's is (it never asks for D3D11_CREATE_DEVICE_SINGLETHREADED)
        bool freeThreaded = false;
        if (auto* unity = static_cast<ID3D11Resource*>(g_unityTexture.load()))
        {
            ComPtr<ID3D11Device> device;
            unity->GetDevice(&device);
            freeThreaded = device && (device->GetCreationFlags() & D3D11_CREATE_DEVICE_SINGLETHREADED) == 0;
        }
        g_initThread = freeThreaded ? CreateThread(nullptr, 0, InitThread, nullptr, 0, nullptr) : nullptr;
        if (!g_initThread)
        {
            Log(freeThreaded ? "CreateThread failed (%lu): starting on the render thread" :
                               "the game's D3D11 device is single-threaded (or unknown): starting on the render thread (%lu)", GetLastError());
            int ok = 0;
            const int code = InitGuarded(&ok);
            g_initStep = 0;
            if (!(code == 0 && ok) && g_failureKind.load() == FailNone)
                g_failureKind = FailInit; // 2026-11-13 (FailureKind)
            g_state = code == 0 && ok ? StateReady : StateFailed;
        }
    }

    // such exceptions end the bridge, not the game; this function holds no C++ objects, which SEH requires
    int HandleEventGuarded(int eventId, int frame)
    {
        __try
        {
            HandleEvent(eventId, frame);
            return 0;
        }
        __except (ExceptionFilterWhere(GetExceptionInformation()))
        {
            return static_cast<int>(GetExceptionCode());
        }
    }

    // after a fault the bridge may be half broken: releasing the game's GPU waits must not fault again unguarded
    int ReleaseWaitersGuarded(Bridge& b)
    {
        __try
        {
            ReleaseWaiters(b);
            return 0;
        }
        __except (ExceptionFilter(GetExceptionCode()))
        {
            return static_cast<int>(GetExceptionCode());
        }
    }

    void Guarded(int eventId, int frame)
    {
        const int exceptionCode = HandleEventGuarded(eventId, frame);
        if (exceptionCode != 0)
        {
            // 2026-11-13 (FailureKind): the start runs guarded inside InitGuarded, so this is a running bridge's event
            g_failureKind = g_bridge && DeviceRemoved(g_bridge->dev12.Get()) ? FailDeviceLost : FailRunning;
            g_state = StateFailed;
            Log("exception 0x%08X in render event %d%s: the bridge stopped", static_cast<unsigned>(exceptionCode), eventId, g_faultWhere);
            if (g_bridge)
                ReleaseWaitersGuarded(*g_bridge);
        }
    }

    void __stdcall OnRenderEvent(int eventId)
    {
        Guarded(eventId, -1);
    }

    // command-buffer events carry the frame number they belong to as their data pointer
    void __stdcall OnRenderEventAndData(int eventId, void* data)
    {
        // 2026-11-12: texture compression, apart from the bridge's state (it works with the ray tracing off or failed)
        if (eventId == TexCompress::EventCompress || eventId == TexCompress::EventRelease)
        {
            TexCompress::Event(eventId, static_cast<int>(reinterpret_cast<intptr_t>(data)));
            return;
        }
        Guarded(eventId, static_cast<int>(reinterpret_cast<intptr_t>(data)));
    }

    int CopyText(const std::string& text, char* buffer, int capacity)
    {
        if (!buffer || capacity <= 0)
            return -1;
        const int length = static_cast<int>(text.size() < static_cast<size_t>(capacity - 1) ? text.size() : static_cast<size_t>(capacity - 1));
        memcpy(buffer, text.data(), static_cast<size_t>(length));
        buffer[length] = '\0';
        return length;
    }

    bool Finite(const float* values, int count)
    {
        for (int i = 0; i < count; i++)
            if (!std::isfinite(values[i]))
                return false;
        return true;
    }

    bool SetCameraFields(Camera& camera, const float* position3, const float* invViewProj16, const float* invGpuViewProj16, const float* light3)
    {
        if (!position3 || !invViewProj16 || !Finite(position3, 3) || !Finite(invViewProj16, 16))
            return false;
        if (invGpuViewProj16 && !Finite(invGpuViewProj16, 16))
            return false;
        memcpy(camera.position, position3, sizeof(camera.position));
        memcpy(camera.invViewProj, invViewProj16, sizeof(camera.invViewProj));
        if (invGpuViewProj16)
            memcpy(camera.invGpuViewProj, invGpuViewProj16, sizeof(camera.invGpuViewProj));
        if (light3 && Finite(light3, 3))
        {
            const float length = std::sqrt(light3[0] * light3[0] + light3[1] * light3[1] + light3[2] * light3[2]);
            if (length > 1e-6f)
                for (int i = 0; i < 3; i++)
                    camera.light[i] = light3[i] / length;
        }
        camera.valid = true;
        return true;
    }
}

// ---- exports (C# side: managed/RtBridgePlugin.cs)

RTB_API UnityRenderingEvent RTB_GetRenderEventFunc()
{
    return OnRenderEvent;
}

// for CommandBuffer.IssuePluginEventAndData: EventTrace (10) / EventComposite (11), data = the frame number
RTB_API UnityRenderingEventAndData RTB_GetRenderEventAndDataFunc()
{
    return OnRenderEventAndData;
}

// 2026-11-12: a texture (ID3D11Resource*, RGBA8 / BGRA8, typeless or UNORM, sides a multiple of 4) to be compressed to BC7.
// Returns the ID3D11ShaderResourceView* of the BC7 texture for Texture2D.CreateExternalTexture (null: not compressed) and *id
// the job: CommandBuffer.IssuePluginEventAndData(RTB_GetRenderEventAndDataFunc(), 300, id) right after encodes it from the
// source as the render thread has it then; event 301 with the id releases it once Unity's texture is destroyed.
// srgb: the view decodes sRGB (a linear-space project's sRGB texture); candidates: two-subset partitions tried (1 - 4).
RTB_API void* RTB_TexCompressBegin(void* source, int srgb, int candidates, int* id)
{
    return TexCompress::Begin(source, srgb != 0, candidates, id);
}

// counts4: encoded, failed, released, live; mb2: the live BC7 textures, what they would take uncompressed
// 2026-11-12: what Unity's GetNativeTexturePtr hands out for a compressed card texture: 1 its BC7 texture, 2 the view it was made
// from, 0 neither (logged once by the managed side: the bridge's copies for the rays read either way, UnityResource)
RTB_API int RTB_TexCompressPointerKind(void* pointer)
{
    std::lock_guard<std::mutex> lock(TexCompress::g_mutex);
    for (auto& job : TexCompress::g_jobs)
    {
        if (pointer == job.second.target.Get())
            return 1;
        if (pointer == job.second.view.Get())
            return 2;
    }
    return 0;
}

RTB_API int RTB_TexCompressStats(int* counts4, double* mb2)
{
    std::lock_guard<std::mutex> lock(TexCompress::g_mutex);
    if (counts4)
    {
        counts4[0] = TexCompress::g_encoded.load();
        counts4[1] = TexCompress::g_failed.load();
        counts4[2] = TexCompress::g_released.load();
        counts4[3] = static_cast<int>(TexCompress::g_jobs.size());
    }
    if (mb2)
    {
        mb2[0] = static_cast<double>(TexCompress::g_liveBytes.load()) / (1024.0 * 1024.0);
        mb2[1] = static_cast<double>(TexCompress::g_liveSourceBytes.load()) / (1024.0 * 1024.0);
    }
    return TexCompress::g_initOk ? 1 : (TexCompress::g_initTried ? -1 : 0);
}

// 2026-11-13: a card image's size (PNG or JPEG by its bytes; ImageDecode.h, any thread): 0 and *width, *height, or a negative
// ImageDecode.h Result (not PNG / JPEG, CMYK, a colour key, too large, unreadable): left to Material Editor's own decoder
RTB_API int RTB_ImageSize(const void* data, int length, int* width, int* height)
{
    return length > 0 ? imagedecode::Size(data, static_cast<size_t>(length), width, height) : imagedecode::BadArguments;
}

// 2026-11-13: the image decoded into out (width x height RGBA8, straight alpha, rows bottom-up as Texture2D.LoadRawTextureData
// takes them; outBytes at least width * height * 4): 0, or a negative ImageDecode.h Result. Meant for worker threads (COM joined
// there once, multithreaded); never throws
RTB_API int RTB_ImageDecode(const void* data, int length, void* out, long long outBytes)
{
    if (length <= 0 || outBytes <= 0)
        return imagedecode::BadArguments;
    return imagedecode::Decode(data, static_cast<size_t>(length), out, static_cast<size_t>(outBytes));
}

// 2026-11-11: super resolution (Upscale.h). backend 0 off / 1 FSR / 2 DLSS; the screen's size the output is made at
RTB_API void RTB_UpscaleConfigure(int backend, int displayWidth, int displayHeight)
{
    g_upscaleBackend = backend;
    g_upscaleDisplayWidth = displayWidth;
    g_upscaleDisplayHeight = displayHeight;
}

// 2026-11-12: the upscaler the user chose (0 off, 1 FSR, 2 DLSS), told before the bridge starts: Streamline is loaded only for
// DLSS. RTB_DlssLoaded: 1 when Streamline is up on the running bridge (a DLSS choice made later needs the bridge started again)
// 2026-11-12: the bridge's start, shown by the badge: the step under way (1 Streamline, 2 devices, 3 shared objects, 4 ray
// tracing pipeline, 5 static resources, 6 DLSS on the device, 7 liquid kernels; 0 not starting) and the seconds in that step and
// in all. A new build's first start compiles the pipeline and the liquid kernels: about 20 s on an RTX 4090
RTB_API int RTB_GetInitProgress(float* stepSeconds, float* totalSeconds)
{
    const int step = g_initStep.load();
    const double now = NowMs();
    if (stepSeconds)
        *stepSeconds = step > 0 ? static_cast<float>((now - g_initStepStartedMs.load()) / 1000.0) : 0.0f;
    if (totalSeconds)
        *totalSeconds = step > 0 ? static_cast<float>((now - g_initStartedMs.load()) / 1000.0) : 0.0f;
    return step;
}

RTB_API void RTB_UpscaleWant(int backend)
{
    g_upscaleWanted = backend;
}

RTB_API int RTB_DlssLoaded()
{
    return g_dlss.initialised ? 1 : 0;
}

// 2026-11-13: 1 when the backend (1 FSR, 2 DLSS) can never run in this process: its DLLs missing, Streamline would not start,
// DLSS not on this GPU. The managed side then renders natively (no inner size, no jitter, MSAA back) instead of stretching
RTB_API int RTB_UpscaleUnavailable(int backend)
{
    if (backend == 1)
        return g_fsrUnavailable.load() != 0 || g_fsrBridgeFailed.load() != 0 ? 1 : 0; // 2026-11-14: or failed on this bridge
    if (backend == 2)
        return g_dlssUnavailable.load() != 0 || !StreamlineAllowed() ? 1 : 0; // 2026-11-14: known before any start tries it
    return 0;
}

// 2026-12-12: why the backend (1 FSR, 2 DLSS) cannot run: the kind (UpscaleWhyKind, 0 none known), the API's error code, the log's
// own line (UTF-8), and for DLSS the versions (12 ints: the driver found, asked for, Windows found, asked for; 3 each)
RTB_API int RTB_UpscaleReason(int backend, int* error, int* versions, int versionCount, char* text, int capacity)
{
    if (error)
        *error = 0;
    if (text && capacity > 0)
        text[0] = 0;
    for (int i = 0; versions && i < versionCount; i++)
        versions[i] = 0;
    if (backend != 1 && backend != 2)
        return WhyNone;
    std::lock_guard<std::mutex> lock(g_upscaleWhyMutex);
    const UpscaleWhy& w = g_upscaleWhy[backend];
    if (error)
        *error = w.error;
    if (text && capacity > 0)
        snprintf(text, static_cast<size_t>(capacity), "%s", w.text.c_str());
    for (int i = 0; versions && i < versionCount && i < 12; i++)
        versions[i] = i < 6 ? w.driver[i] : w.os[i - 6];
    if (w.kind == WhyNone && backend == 2 && !StreamlineAllowed())
        return StreamlineWhy(); // known before any start tries it
    return w.kind;
}

// quality 0 .. 3 (DLSS's mode: quality, balanced, performance, ultra performance); jitterFlip a measurement (bit 0 y, bit 1 x)
RTB_API void RTB_UpscaleOptions(int quality, int jitterFlip, int rayMotion, int late)
{
    g_upscaleLate = late; // 2026-11-11: the upscale a frame late, inside the next ray tracing submission
    if (g_upscaleQuality.load() != quality)
        g_fsrBridgeFailed = 0; // 2026-11-14: another inner size, FSR tried again
    g_upscaleQuality = quality;
    g_upscaleJitterFlip = jitterFlip;
    g_upscaleRayMotion = rayMotion; // 2026-11-11: the motion vectors from the rays (ScreenMotionRayGen), not Unity's
}

// DLSS's constants for ring slot (before RTB_UpscaleFrame of the same slot): 4 row-major matrices (view -> clip, clip -> view,
// clip -> last clip, last clip -> clip; no jitter), the camera's position, up, right, forward, its aspect ratio (77 floats)
RTB_API void RTB_UpscaleCamera(int slot, const float* values, int count)
{
    if (slot < 0 || slot >= UpscaleRing || !values || count < 77)
        return;
    std::lock_guard<std::mutex> lock(g_upscaleMutex);
    std::copy(values, values + 77, g_upscaleFrames[slot].camera);
    g_upscaleFrames[slot].hasCamera = true;
}

// 2026-12-12 (docs/hdr): the HDR output's picture at the inner size, upscaled beside the SDR one; after RTB_UpscaleFrame of the same
// slot, before its event
RTB_API void RTB_UpscaleHdrPicture(int slot, void* picture)
{
    if (slot < 0 || slot >= UpscaleRing)
        return;
    std::lock_guard<std::mutex> lock(g_upscaleMutex);
    g_upscaleFrames[slot].hdr = picture;
}

// one frame's parameters into ring slot (0 .. 3), then GL.IssuePluginEvent(RTB_GetRenderEventFunc(), 200 + slot) the same frame
RTB_API void RTB_UpscaleFrame(int slot, void* color, void* motion, float jitterX, float jitterY, float motionScaleX, float motionScaleY,
                              float cameraNear, float cameraFar, float fovY, float frameMs, float sharpness, int renderWidth, int renderHeight,
                              int reset)
{
    if (slot < 0 || slot >= UpscaleRing)
        return;
    UpscaleFrame f;
    f.color = color;
    f.motion = motion;
    f.jitterX = jitterX;
    f.jitterY = jitterY;
    f.motionScaleX = motionScaleX;
    f.motionScaleY = motionScaleY;
    f.cameraNear = cameraNear;
    f.cameraFar = cameraFar;
    f.fovY = fovY;
    f.frameMs = frameMs;
    f.sharpness = sharpness;
    f.renderWidth = renderWidth;
    f.renderHeight = renderHeight;
    f.reset = reset;
    std::lock_guard<std::mutex> lock(g_upscaleMutex);
    std::copy(std::begin(g_upscaleFrames[slot].camera), std::end(g_upscaleFrames[slot].camera), f.camera); // RTB_UpscaleCamera's
    f.hasCamera = g_upscaleFrames[slot].hasCamera;
    g_upscaleFrames[slot] = f;
}

// 1 running, 0 not yet, -1 cannot run; the output's D3D11 texture and size (null until made)
RTB_API int RTB_UpscaleStatus(void** output, int* width, int* height, int* frames)
{
    if (output)
        *output = g_upscaleOutput.load();
    if (width)
        *width = g_upscaleOutputWidth.load();
    if (height)
        *height = g_upscaleOutputHeight.load();
    if (frames)
        *frames = g_upscaleFrames_done.load();
    return g_upscaleStatus.load();
}

// any texture of the game's D3D11 device (Texture.GetNativeTexturePtr); read on the render thread at init
RTB_API void RTB_SetUnityTexture(void* texture)
{
    g_unityTexture = texture;
}

RTB_API void RTB_SetOutputSize(int width, int height)
{
    g_requestedWidth = width < 64 ? 64 : (width > 4096 ? 4096 : width);
    g_requestedHeight = height < 64 ? 64 : (height > 4096 ? 4096 : height);
}

RTB_API void RTB_SetTime(float seconds)
{
    g_time = seconds;
}

// Adds or updates a mesh. vertices: x y z per vertex in the mesh's own space, or null to keep the previous ones (an
// accessory that only moves); indices: 3 per triangle, or null to keep the previous ones; transform: row-major 3x4 from
// mesh space to world space. The data is copied. Returns 0, or -1 when rejected (index out of range, sizes, NaNs).
// 2026-11-11 (M1: 64 calls a frame took 12.8 ms with twelve characters, for 71k vertices): the time in RTB_SetMesh and the
// part of it spent waiting for the scene's lock, summed until read (RTB_GetSetMeshStats)
static std::atomic<long long> g_setMeshNs{0}, g_setMeshLockNs{0};
static std::atomic<int> g_setMeshCalls{0};

struct SetMeshTimer
{
    std::chrono::steady_clock::time_point start = std::chrono::steady_clock::now();
    ~SetMeshTimer()
    {
        g_setMeshNs += std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now() - start).count();
        g_setMeshCalls++;
    }
};

RTB_API void RTB_GetSetMeshStats(double* out3)
{
    if (!out3)
        return;
    out3[0] = static_cast<double>(g_setMeshNs.exchange(0)) / 1e6;
    out3[1] = static_cast<double>(g_setMeshLockNs.exchange(0)) / 1e6;
    out3[2] = static_cast<double>(g_setMeshCalls.exchange(0));
}

RTB_API int RTB_SetMesh(int id, const float* vertices, int vertexCount, const int* indices, int indexCount, const float* transform)
{
    SetMeshTimer timer;
    if (!transform || !Finite(transform, 12))
        return -1;
    if (vertices && (vertexCount <= 0 || vertexCount > MaxVertices || !Finite(vertices, vertexCount * 3)))
        return -1;
    if (indices && (indexCount < 3 || indexCount > MaxIndices))
        return -1;
    uint32_t maxIndex = 0;
    if (indices)
        for (int i = 0; i < indexCount; i++)
        {
            if (indices[i] < 0)
                return -1;
            maxIndex = std::max(maxIndex, static_cast<uint32_t>(indices[i]));
        }
    // copies made outside the lock (they can be megabytes)
    std::shared_ptr<const std::vector<float>> vertexCopy =
        vertices ? std::make_shared<const std::vector<float>>(vertices, vertices + static_cast<size_t>(vertexCount) * 3) : nullptr;
    std::shared_ptr<const std::vector<uint32_t>> indexCopy =
        indices ? std::make_shared<const std::vector<uint32_t>>(reinterpret_cast<const uint32_t*>(indices), reinterpret_cast<const uint32_t*>(indices) + indexCount)
                : nullptr;

    const auto lockStart = std::chrono::steady_clock::now();
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_setMeshLockNs += std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now() - lockStart).count();
    // indices must fit the vertices they come with, or the ones the mesh already has (the render thread checks again)
    auto existing = g_scene.find(id);
    const size_t knownVertices = vertices ? static_cast<size_t>(vertexCount)
                                          : (existing != g_scene.end() && existing->second.vertices ? existing->second.vertices->size() / 3 : 0);
    if (indices && maxIndex >= knownVertices)
        return -1;
    if (!indices && vertices && existing != g_scene.end() && existing->second.indices && existing->second.maxIndex >= knownVertices)
        return -1;
    SceneMesh& mesh = g_scene[id];
    if (vertexCopy)
    {
        mesh.vertices = std::move(vertexCopy);
        mesh.vertexVersion++;
    }
    if (indexCopy)
    {
        mesh.indices = std::move(indexCopy);
        mesh.maxIndex = maxIndex;
        mesh.indexVersion++;
    }
    memcpy(mesh.transform, transform, sizeof(mesh.transform));
    return 0;
}

// 0.6.1: what a mesh is: 0 a character's (casts the key light's shadows, occludes), 1 the room's (occludes only)
// 0.8.1: 2 the room's, letting light through (it glows). 0.8.5: 3 the room's, casting no shadow in Unity (blocks lamps
// inside the room only). 0.8.6: 4 / 5 as 1 / 3, of the room's shell (lights casting no shadow in Unity pass it). A room
// mesh still being read from the GPU gets its entry now and keeps the kind.
RTB_API int RTB_SetMeshKind(int id, int kind)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    auto mesh = g_scene.find(id);
    if (mesh == g_scene.end())
    {
        if (kind < 1 || kind > 5)
            return -1;
        mesh = g_scene.emplace(id, SceneMesh()).first;
    }
    static const UINT masks[6] = {MaskScene, MaskRoom, MaskRoomLit, MaskRoomNoShadow, MaskRoomShell, MaskRoomShellNoShadow};
    mesh->second.mask = kind >= 0 && kind <= 5 ? masks[kind] : MaskScene;
    return 0;
}

RTB_API void RTB_RemoveMesh(int id)
{
    {
        std::lock_guard<std::mutex> lock(g_gpuReadMutex);
        g_gpuReads.erase(std::remove_if(g_gpuReads.begin(), g_gpuReads.end(), [id](const GpuMeshRead& r) { return r.id == id; }), g_gpuReads.end());
    }
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_scene.erase(id);
    g_gpuReadCancelled.insert(id); // a read already taken by the render thread must not bring it back
}

RTB_API void RTB_ClearMeshes()
{
    std::vector<int> reading; // 0.10.71: reads in flight finish frames later: they must not bring their meshes back
    {
        std::lock_guard<std::mutex> lock(g_gpuReadMutex);
        g_gpuReads.clear();
        for (const auto& entry : g_gpuReadLatest)
            reading.push_back(entry.first);
        g_gpuReadLatest.clear();
    }
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_scene.clear();
    g_palettes.clear();
    g_gpuReadCancelled.insert(reading.begin(), reading.end());
}

// 0.9.0: GPU skinning. A skinned mesh's skin: per vertex four bone slots (slots4) and weights (weights4), per slot its
// bindpose (3 rows of 4 floats, mesh space -> bone space) and the index of its bone in palette (paletteIndex). The mesh's
// vertices (RTB_SetMesh) are then its rest pose in its own space, posed in world space on the GPU each frame the palette
// changes (RTB_SetPalette), and its transform is ignored. slots4 null: the skin goes (the vertices are posed as sent).
// Returns 0, or -1 when rejected.
RTB_API int RTB_SetSkin(int id, int palette, const int* slots4, const float* weights4, int vertexCount, const float* bindposes12,
                        const int* paletteIndex, int slotCount)
{
    if (id == 0)
        return -1;
    std::shared_ptr<SkinData> skin;
    if (slots4)
    {
        if (!weights4 || !bindposes12 || !paletteIndex || vertexCount <= 0 || vertexCount > MaxVertices || slotCount <= 0 || slotCount > 65535 ||
            !Finite(weights4, vertexCount * 4) || !Finite(bindposes12, slotCount * 12))
            return -1;
        skin = std::make_shared<SkinData>();
        skin->vertexCount = static_cast<uint32_t>(vertexCount);
        skin->slotCount = static_cast<uint32_t>(slotCount);
        skin->influences.assign(static_cast<size_t>(vertexCount) * 6, 0u);
        for (int v = 0; v < vertexCount; v++)
            for (int i = 0; i < 4; i++)
            {
                int slot = slots4[v * 4 + i];
                float weight = weights4[v * 4 + i];
                if (slot < 0 || slot >= slotCount)
                {
                    if (weight > 0.0f)
                        return -1;
                    slot = 0;
                    weight = 0.0f;
                }
                skin->influences[static_cast<size_t>(v) * 6 + static_cast<size_t>(i / 2)] |= static_cast<uint32_t>(slot) << (16 * (i & 1));
                memcpy(&skin->influences[static_cast<size_t>(v) * 6 + 2 + static_cast<size_t>(i)], &weight, sizeof(float));
            }
        skin->slots.assign(static_cast<size_t>(slotCount) * 16, 0u);
        for (int s = 0; s < slotCount; s++)
        {
            if (paletteIndex[s] < 0 || paletteIndex[s] > 65535)
                return -1;
            memcpy(&skin->slots[static_cast<size_t>(s) * 16], bindposes12 + static_cast<size_t>(s) * 12, 12 * sizeof(float));
            skin->slots[static_cast<size_t>(s) * 16 + 12] = static_cast<uint32_t>(paletteIndex[s]);
            skin->maxBone = std::max(skin->maxBone, static_cast<uint32_t>(paletteIndex[s]));
        }
    }
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    SceneMesh& mesh = g_scene[id];
    mesh.skin = std::move(skin);
    mesh.palette = palette;
    mesh.skinVersion++;
    return 0;
}

// 2026-11-11: a GPU-skinned mesh's blend shapes: per vertex the first of its entries (offsets, vertexCount + 1, the last the
// entry count), per entry its shape frame (shapes) and its position and normal deltas (deltas6, mesh space). shapeCount 0 or
// offsets null: none. The weights per shape frame follow each frame (RTB_SetMorphWeights). Returns 0, or -1 when rejected.
RTB_API int RTB_SetMorphs(int id, const int* offsets, const int* shapes, const float* deltas6, int entryCount, int vertexCount, int shapeCount)
{
    if (id == 0)
        return -1;
    std::shared_ptr<MorphData> morphs;
    if (offsets && shapeCount > 0)
    {
        if (!shapes || !deltas6 || entryCount < 0 || entryCount > 64 * 1024 * 1024 || vertexCount <= 0 || vertexCount > MaxVertices ||
            shapeCount > 65535 || offsets[0] != 0 || offsets[vertexCount] != entryCount || !Finite(deltas6, entryCount * 6))
            return -1;
        morphs = std::make_shared<MorphData>();
        morphs->vertexCount = static_cast<uint32_t>(vertexCount);
        morphs->shapeCount = static_cast<uint32_t>(shapeCount);
        morphs->offsets.resize(static_cast<size_t>(vertexCount) + 1);
        for (int v = 0; v <= vertexCount; v++)
        {
            if (offsets[v] < 0 || offsets[v] > entryCount || (v > 0 && offsets[v] < offsets[v - 1]))
                return -1;
            morphs->offsets[static_cast<size_t>(v)] = static_cast<uint32_t>(offsets[v]);
        }
        morphs->entries.resize(static_cast<size_t>(entryCount) * 7);
        for (int e = 0; e < entryCount; e++)
        {
            if (shapes[e] < 0 || shapes[e] >= shapeCount)
                return -1;
            morphs->entries[static_cast<size_t>(e) * 7] = static_cast<uint32_t>(shapes[e]);
            memcpy(&morphs->entries[static_cast<size_t>(e) * 7 + 1], deltas6 + static_cast<size_t>(e) * 6, 6 * sizeof(float));
        }
    }
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    SceneMesh& mesh = g_scene[id];
    mesh.morphs = std::move(morphs);
    mesh.morphVersion++;
    return 0;
}

// 2026-11-11: this frame's blend shape weights (per shape frame, 0-1 as Unity applies them) of a mesh given RTB_SetMorphs.
RTB_API int RTB_SetMorphWeights(int id, const float* weights, int count)
{
    if (id == 0 || !weights || count <= 0 || count > 65535 || !Finite(weights, count))
        return -1;
    auto copy = std::make_shared<const std::vector<float>>(weights, weights + count);
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    auto it = g_scene.find(id);
    if (it == g_scene.end())
        return -1;
    it->second.morphWeights = std::move(copy);
    it->second.morphWeightsVersion = ++g_paletteVersion;
    return 0;
}

// 0.9.0: a character's bones this frame: count world matrices (3 rows of 4 floats each). Returns 0, or -1 when rejected.
RTB_API int RTB_SetPalette(int palette, const float* matrices12, int count)
{
    if (!matrices12 || count <= 0 || count > 65536 || !Finite(matrices12, count * 12))
        return -1;
    auto copy = std::make_shared<const std::vector<float>>(matrices12, matrices12 + static_cast<size_t>(count) * 12);
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    Palette& entry = g_palettes[palette];
    entry.matrices = std::move(copy);
    entry.version = ++g_paletteVersion;
    return 0;
}

RTB_API void RTB_RemovePalette(int palette)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_palettes.erase(palette);
}

// 0.9.0: meshes posed on the GPU and bottom levels refitted in the last traced frame
RTB_API void RTB_GetSkinStats(int* skinned, int* refits)
{
    if (skinned)
        *skinned = g_statSkinned.load();
    if (refits)
        *refits = g_statRefits.load();
}

// 0.6.3: a room mesh Unity keeps only on the GPU. vertexBuffer / indexBuffer: Mesh.GetNativeVertexBufferPtr(stream) /
// GetNativeIndexBufferPtr (ID3D11Buffer*); positionFormat 0 = 3 floats, 1 = 3 halves; index32 0 = 16-bit indices;
// starts / counts / bases: the triangle submeshes. Read back on the render thread at the next frame, then traced like any
// room mesh (MaskRoom). Returns 0, or -1 when rejected.
RTB_API int RTB_SetMeshFromGpu(int id, void* vertexBuffer, void* indexBuffer, int stride, int positionOffset, int positionFormat, int vertexCount,
                               int index32, const int* starts, const int* counts, const int* bases, int submeshCount, const float* transform)
{
    if (!vertexBuffer || !indexBuffer || !starts || !counts || !bases || !transform || !Finite(transform, 12))
        return -1;
    if (stride <= 0 || stride > 256 || positionOffset < 0 || positionOffset + (positionFormat == 1 ? 6 : 12) > stride ||
        (positionFormat != 0 && positionFormat != 1) || vertexCount <= 0 || vertexCount > MaxVertices || submeshCount <= 0 || submeshCount > 64)
        return -1;
    GpuMeshRead read;
    read.id = id;
    read.vertices = static_cast<ID3D11Buffer*>(vertexBuffer);
    read.indices = static_cast<ID3D11Buffer*>(indexBuffer);
    read.stride = static_cast<UINT>(stride);
    read.positionOffset = static_cast<UINT>(positionOffset);
    read.positionFormat = static_cast<UINT>(positionFormat);
    read.vertexCount = static_cast<UINT>(vertexCount);
    read.index32 = index32 != 0;
    for (int i = 0; i < submeshCount; i++)
    {
        if (starts[i] < 0 || counts[i] < 0)
            return -1;
        read.starts.push_back(static_cast<uint32_t>(starts[i]));
        read.counts.push_back(static_cast<uint32_t>(counts[i]));
        read.bases.push_back(bases[i]);
    }
    memcpy(read.transform, transform, sizeof(read.transform));
    {
        std::lock_guard<std::mutex> lock(g_sceneMutex);
        g_gpuReadCancelled.erase(id);
    }
    std::lock_guard<std::mutex> lock(g_gpuReadMutex);
    read.sequence = ++g_gpuReadSequence; // 0.10.71: this is now the mesh's newest read
    g_gpuReadLatest[id] = read.sequence;
    g_gpuReads.push_back(std::move(read));
    return 0;
}

// 0.6.6: as RTB_SetMeshFromGpu, with uv0 and uv1 read too (buffers[3] = position, uv0, uv1 vertex buffers; formats:
// position 0 float3 / 1 half3, uvs 0 float2 / 1 half2 / -1 none) and each submesh's material (RTB_SetRoomMaterial ids)
RTB_API int RTB_SetMeshFromGpu2(int id, void* const* buffers, const int* strides, const int* offsets, const int* formats, int vertexCount,
                                void* indexBuffer, int index32, const int* starts, const int* counts, const int* bases, const int* materials,
                                int submeshCount, const float* transform)
{
    if (!buffers || !strides || !offsets || !formats || !buffers[0] || !indexBuffer || !starts || !counts || !bases || !transform ||
        !Finite(transform, 12))
        return -1;
    const int stride = strides[0], positionOffset = offsets[0], positionFormat = formats[0];
    if (stride <= 0 || stride > 256 || positionOffset < 0 || positionOffset + (positionFormat == 1 ? 6 : 12) > stride ||
        (positionFormat != 0 && positionFormat != 1) || vertexCount <= 0 || vertexCount > MaxVertices || submeshCount <= 0 || submeshCount > 64)
        return -1;
    GpuMeshRead read;
    read.id = id;
    read.vertices = static_cast<ID3D11Buffer*>(buffers[0]);
    read.indices = static_cast<ID3D11Buffer*>(indexBuffer);
    read.stride = static_cast<UINT>(stride);
    read.positionOffset = static_cast<UINT>(positionOffset);
    read.positionFormat = static_cast<UINT>(positionFormat);
    read.vertexCount = static_cast<UINT>(vertexCount);
    read.index32 = index32 != 0;
    for (int c = 0; c < 2; c++)
    {
        const int format = formats[1 + c], uvStride = strides[1 + c], uvOffset = offsets[1 + c];
        if (format < 0 || !buffers[1 + c] || uvStride <= 0 || uvStride > 256 || uvOffset < 0 || uvOffset + (format == 1 ? 4 : 8) > uvStride ||
            format > 1)
            continue;
        read.uvBuffers[c] = static_cast<ID3D11Buffer*>(buffers[1 + c]);
        read.uvStrides[c] = static_cast<UINT>(uvStride);
        read.uvOffsets[c] = static_cast<UINT>(uvOffset);
        read.uvFormats[c] = format;
    }
    for (int i = 0; i < submeshCount; i++)
    {
        if (starts[i] < 0 || counts[i] < 0)
            return -1;
        read.starts.push_back(static_cast<uint32_t>(starts[i]));
        read.counts.push_back(static_cast<uint32_t>(counts[i]));
        read.bases.push_back(bases[i]);
        if (materials)
            read.materials.push_back(materials[i]);
    }
    memcpy(read.transform, transform, sizeof(read.transform));
    {
        std::lock_guard<std::mutex> lock(g_sceneMutex);
        g_gpuReadCancelled.erase(id);
    }
    std::lock_guard<std::mutex> lock(g_gpuReadMutex);
    read.sequence = ++g_gpuReadSequence; // 0.10.71: this is now the mesh's newest read
    g_gpuReadLatest[id] = read.sequence;
    g_gpuReads.push_back(std::move(read));
    return 0;
}

// 2026-11-13 (managed/Geometry/UnreadableMeshes.cs): one of Unity's D3D11 buffers (GetNativeVertexBufferPtr / GetNativeIndexBufferPtr)
// read back whole for C#, with the room meshes' reads on the render thread (copied in one frame, read in a later one, never
// waiting). Returns a handle (> 0), 0 when refused (no buffer, 256 reads already waiting).
RTB_API int RTB_ReadBufferBegin(void* buffer)
{
    if (!buffer)
        return 0;
    std::lock_guard<std::mutex> lock(g_rawReadMutex);
    if (g_rawReads.size() >= 256)
        return 0;
    g_rawReadNext = g_rawReadNext >= 0x7fffffff ? 1 : g_rawReadNext + 1;
    RawBufferRead& r = g_rawReads[g_rawReadNext];
    r = RawBufferRead();
    r.buffer = static_cast<ID3D11Buffer*>(buffer);
    return g_rawReadNext;
}

// the read's state: its size in bytes once read, 0 while it is copied, -1 failed or no such read
RTB_API int RTB_ReadBufferSize(int handle)
{
    std::lock_guard<std::mutex> lock(g_rawReadMutex);
    auto it = g_rawReads.find(handle);
    if (it == g_rawReads.end() || it->second.state < 0)
        return -1;
    return it->second.state == 2 ? static_cast<int>(it->second.bytes.size()) : 0;
}

// the bytes read into out (capacity: its size), the read dropped; the count copied, 0 not read yet (kept), -1 failed, no such
// read or out too small (dropped)
RTB_API int RTB_ReadBufferTake(int handle, void* out, int capacity)
{
    std::lock_guard<std::mutex> lock(g_rawReadMutex);
    auto it = g_rawReads.find(handle);
    if (it == g_rawReads.end())
        return -1;
    if (it->second.state == 0 || it->second.state == 1)
        return 0;
    int result = -1;
    if (it->second.state == 2 && out && capacity >= static_cast<int>(it->second.bytes.size()))
    {
        memcpy(out, it->second.bytes.data(), it->second.bytes.size());
        result = static_cast<int>(it->second.bytes.size());
    }
    g_rawReads.erase(it);
    return result;
}

RTB_API void RTB_ReadBufferDrop(int handle)
{
    std::lock_guard<std::mutex> lock(g_rawReadMutex);
    g_rawReads.erase(handle);
}

// 0.6.6: a room material: its main texture (copied small, sRGB) times tint is the colour rays see; st = _MainTex_ST
RTB_API int RTB_SetRoomMaterial(int id, void* texture, long long textureKey, const float* st4, const float* tint4)
{
    if (id == 0 || !st4 || !tint4 || !Finite(st4, 4) || !Finite(tint4, 4))
        return -1;
    ComPtr<ID3D11Resource> reference;
    if (texture)
        reference = UnityResource(texture);
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    SceneMaterial& material = g_materials[id];
    if (material.texture)
        g_texturesToRelease.push_back(std::move(material.texture));
    material.texture = std::move(reference);
    material.textureKey = static_cast<uint64_t>(textureKey);
    memcpy(material.st, st4, sizeof(material.st));
    memcpy(material.tint, tint4, sizeof(material.tint));
    material.alphaTest = false;
    material.color = true;
    return 0;
}

// 0.6.6: a readable room mesh's lightmap coordinates (uv1), after RTB_SetMesh
RTB_API int RTB_SetMeshUV1(int id, const float* uv1s, int vertexCount)
{
    if (!uv1s || vertexCount <= 0 || vertexCount > MaxVertices || !Finite(uv1s, vertexCount * 2))
        return -1;
    auto copy = std::make_shared<const std::vector<float>>(uv1s, uv1s + static_cast<size_t>(vertexCount) * 2);
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    auto it = g_scene.find(id);
    if (it == g_scene.end() || (it->second.vertices && it->second.vertices->size() / 3 != static_cast<size_t>(vertexCount)))
        return -1;
    it->second.uv1s = std::move(copy);
    it->second.uv1Version++;
    return 0;
}

// 0.6.6: which lightmap a room mesh uses (Renderer.lightmapIndex, -1 none) and its lightmapScaleOffset; may come before
// the mesh itself (a GPU read still waiting)
RTB_API int RTB_SetMeshLightmap(int id, int lightmap, const float* st4)
{
    if (!st4 || !Finite(st4, 4))
        return -1;
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    SceneMesh& mesh = g_scene[id];
    mesh.lightmap = lightmap >= 0 && lightmap < 1024 ? lightmap : -1;
    memcpy(mesh.lightmapST, st4, sizeof(mesh.lightmapST));
    return 0;
}

// 0.6.6: one of the scene's lightmaps (LightmapSettings.lightmaps[index].lightmapColor); encoding 0 = HDR as stored,
// 1 = RGBM: rgb * decodeX * a^decodeY (Unity's unity_Lightmap_HDR); null texture forgets it
RTB_API int RTB_SetLightmap(int index, void* texture, long long key, int encoding, float decodeX, float decodeY)
{
    if (index < 0 || index >= 1024 || !std::isfinite(decodeX) || !std::isfinite(decodeY))
        return -1;
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    if (!texture)
    {
        auto it = g_lightmaps.find(index);
        if (it != g_lightmaps.end())
        {
            if (it->second.texture)
                g_texturesToRelease.push_back(std::move(it->second.texture));
            g_lightmaps.erase(it);
        }
        return 0;
    }
    SceneLightmap& lightmap = g_lightmaps[index];
    if (lightmap.texture)
        g_texturesToRelease.push_back(std::move(lightmap.texture));
    lightmap.texture = UnityResource(texture);
    lightmap.key = static_cast<uint64_t>(key);
    lightmap.encoding = encoding == 1 ? 1 : 0;
    lightmap.decode[0] = decodeX;
    lightmap.decode[1] = decodeY;
    return 0;
}

// 0.6.6: ray-traced indirect light (traced with the occlusion): rays per texel (0 - 16), how far they look (m), what a
// ray hitting a character returns, and what one that leaves returns (rgb)
RTB_API void RTB_SetGIParams(int enabled, int rays, float distance, float character, float envR, float envG, float envB)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_giEnabled = enabled != 0;
    g_giRays = std::min(std::max(rays, 0), 16);
    g_giDistance = std::isfinite(distance) ? std::min(std::max(distance, 0.5f), 50.0f) : 6.0f;
    g_giCharacter = std::isfinite(character) ? std::min(std::max(character, 0.0f), 2.0f) : 0.25f;
    const float env[3] = {envR, envG, envB};
    for (int i = 0; i < 3; i++)
        g_giEnvironment[i] = std::isfinite(env[i]) ? std::min(std::max(env[i], 0.0f), 4.0f) : 0.35f;
}

// 0.7.1: the room's realtime lights as a ray landing on the room sees them; 16 floats per light:
// [0-3] position (directional: the direction towards the light), type (1 directional, 2 point, 3 spot)
// [4-7] colour times intensity in the game's colour space, range
// [8-11] the spot's forward direction, cosine of half its angle
// [12-15] Unity culling mask (int bits), 1 = casts shadows, unused, unused
// count 0: rays see the room as before (its texture times its lightmap, or white)
RTB_API void RTB_SetRoomLights(int count, const float* data)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_roomLights.clear();
    if (count <= 0 || !data)
        return;
    count = std::min(count, MaxRoomLights);
    g_roomLights.assign(data, data + static_cast<size_t>(count) * 16);
    for (int i = 0; i < count; i++)
        for (int c = 0; c < 12; c++)
        {
            float& value = g_roomLights[static_cast<size_t>(i) * 16 + c];
            if (!std::isfinite(value))
                value = 0.0f;
        }
}

// 0.7.1: Unity's ambient light (its ambient probe above, at the horizon, below) and whether the game draws in gamma space
RTB_API void RTB_SetRoomAmbient(const float* sky, const float* equator, const float* ground, int gamma)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    const float* parts[3] = {sky, equator, ground};
    for (int i = 0; i < 3; i++)
        for (int c = 0; c < 3; c++)
            // 0.9.83: no ceiling of 8 (a room's daylight through its windows, scaled with its lights by the calibration: x200)
            g_roomAmbient[i][c] = parts[i] && std::isfinite(parts[i][c]) ? std::min(std::max(parts[i][c], 0.0f), 1.0e6f) : 0.0f;
    g_roomGamma = gamma != 0;
}

// 0.9.26: the sun for the physical sky's directional brightness (a direction towards it, above the horizon) and the scale
// of the CIE clear sky distribution; scale 0 turns it off
// 2026-11-12 (generality review): the sun's direction also without the physical sky (scale 0 -> -1 stored: "a sun, no sky
// model"), so the air and the clouds take the scene's sun - whichever light that is - not light 0 (the studio's character
// light, first in the list, lit the whole air white)
RTB_API void RTB_SetSkySun(float x, float y, float z, float scale)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    const float length = std::sqrt(x * x + y * y + z * z);
    if (!(std::isfinite(length) && length > 1e-4f && y > 0.0f))
    {
        g_skySun[0] = g_skySun[1] = g_skySun[2] = 0.0f;
        return;
    }
    g_skySun[0] = x / length;
    g_skySun[1] = z / length;
    g_skySun[2] = std::isfinite(scale) && scale > 0.0f ? std::min(scale, 64.0f) : -1.0f;
}

// 0.9.83: the brightest a ray may bring back (the fireflies' limit), in the scene's units: the managed side raises it with a
// room's light scale (the room's lit walls and its windows' daylight past 16 were cut, its indirect light too dark)
// 0.9.85: the scene's lights were scaled by this factor (a room's calibration): the histories that hold their light (the
// probes' irradiance, the indirect light's and the reflections' histories) are scaled with them on the next frame, so the
// picture follows at once (the probes took seconds to catch up: the calibration's meter read the old light and overshot,
// and a room's lamps were seen coming up slowly)
// 0.9.87: the light the histories hold dropped on the next frame (the probes start afresh from their rays, the screen's
// histories are not used): a new map (the street's daylight in the probes, scaled into a room, faded out over seconds)
// 2026-12-11: the next trace makes every screen target, history and reservoir afresh (as a resize does)
RTB_API void RTB_RebuildScreenTargets()
{
    g_rebuildScreenTargets = true;
}

RTB_API void RTB_ResetLightHistory()
{
    g_historyReset = true;
    g_historyScale = 1.0f;
}

// 2026-11-17 (the standalone renderer line; a test hook): the rays' frame number (the seed of
// all their random numbers: aoFrame, counted from 0 at each fresh bridge) set to this even value on the next traced frame,
// whose histories are dropped with it; counted on from there as always. Never called in normal play: the render bot's
// rayframe command has the converged still call it on its first frame, in the game and in the standalone renderer alike
RTB_API void RTB_SetRayFrame(unsigned int frame)
{
    g_rayFramePending = static_cast<long long>(frame & 0xFFFFEu);
}

RTB_API void RTB_ScaleLightHistory(float factor)
{
    if (!std::isfinite(factor) || factor <= 0.0f)
        return;
    float old = g_historyScale.load();
    while (!g_historyScale.compare_exchange_weak(old, std::min(std::max(old * factor, 1.0e-4f), 1.0e4f)))
    {
    }
}

RTB_API void RTB_SetRayClamp(float value)
{
    if (std::isfinite(value))
        g_rayClamp = std::min(std::max(value, 1.0f), 1.0e5f);
}

// 0.9.78: opacity micromaps on / off (where the device has DXR 1.2): off, the bottom levels are rebuilt without them
// 2026-11-11 (foliage LOD, switchable, in Studio too): cut-out room geometry farther than distance (m) is met by its
// micromaps alone (forced 2-state); on 0 / 1
// 2026-11-11 (M1, measurement only): Unity does not wait for the frame's rays (the picture reads them half-made)
RTB_API void RTB_SetSkipTraceWait(int on)
{
    g_skipTraceWait = on != 0;
}

// 2026-11-11 (measurement): spin this long in the trace event (the render thread)
RTB_API void RTB_SetDebugTraceDelay(float ms)
{
    g_debugTraceDelayMs = std::min(std::max(ms, 0.0f), 50.0f);
}

// 2026-11-11 (M1): the indirect light's candidates every other frame per 32 x 8 tile (a checkerboard turning each frame; a tile
// off carries its reservoirs' history alone where it holds); on 0 / 1
RTB_API void RTB_SetGIInterleave(int on)
{
    g_giInterleave = on != 0;
}

RTB_API void RTB_SetFoliageLod(int on, float distance)
{
    g_foliageLod = on != 0;
    g_foliageLodDistance = std::isfinite(distance) ? std::max(distance, 0.0f) : 15.0f;
}

// how many cut-out room instances were far (forced 2-state) and near in the last traced frame
RTB_API void RTB_GetFoliageLodStats(int* farCount, int* nearCount)
{
    if (farCount)
        *farCount = g_foliageLodFar.load();
    if (nearCount)
        *nearCount = g_foliageLodNear.load();
}

RTB_API void RTB_SetOpacityMicromaps(int on)
{
    g_ommEnabled = on != 0;
}

// 2026-11-12 (the studio's GPU hangs: the frame's first DispatchRays over 2 s right after scenes load, small scenes too; not
// the GPU skinning, the blend shapes, the glowing pieces or the micromaps): a test switch, every bottom level built anew
// instead of refitted, to see whether trees loosened by a refit across a large pose change are what the rays crawl through
RTB_API void RTB_SetDebugNoRefit(int on)
{
    g_noRefit = on != 0;
}

// 2026-11-12: the meshes that entered the top level last (see g_entered), newest last; returns how many were written
RTB_API int RTB_GetRecentEntered(int* ids, int* triangles, int* flags, int max)
{
    std::lock_guard<std::mutex> lock(g_enteredMutex);
    const int n = static_cast<int>(std::min<size_t>(g_entered.size(), static_cast<size_t>(std::max(max, 0))));
    const size_t from = g_entered.size() - static_cast<size_t>(n);
    for (int i = 0; i < n; i++)
    {
        ids[i] = g_entered[from + i].id;
        triangles[i] = static_cast<int>(g_entered[from + i].triangles);
        flags[i] = static_cast<int>(g_entered[from + i].flags);
    }
    return n;
}

// 0.9.86: an indoor map is a building: a ray that leaves it upward (or downward) inside its footprint meets its roof's
// underside (its floor's), not the sky: the souvenir shop has no roof over its ceiling, the sky (scaled with the room's
// lights, x20 - x70) came in at the seams round the ceiling: white bands along the tops of the walls. Off: on = 0
RTB_API void RTB_SetIndoorCap(int on, float roofY, float floorY, float minX, float minZ, float maxX, float maxZ)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    const bool valid = on != 0 && std::isfinite(roofY) && std::isfinite(floorY) && std::isfinite(minX) && std::isfinite(minZ) &&
                       std::isfinite(maxX) && std::isfinite(maxZ) && roofY > floorY && maxX > minX && maxZ > minZ;
    g_indoorCap[0] = valid ? roofY : 0.0f;
    g_indoorCap[1] = valid ? floorY : 0.0f;
    g_indoorCap[2] = valid ? 1.0f : 0.0f;
    g_indoorRect[0] = valid ? minX : 0.0f;
    g_indoorRect[1] = valid ? minZ : 0.0f;
    g_indoorRect[2] = valid ? maxX : 0.0f;
    g_indoorRect[3] = valid ? maxZ : 0.0f;
}

// 0.9.95: how wide a seam of an indoor map may be and still let no sky in (m; 0 off): a ray that leaves the building is
// traced again beside itself, this far over, and where one of those meets the room within half a metre it went out
// through a slit (a wall standing 1 - 2 cm off the floor, a rail off the wall, a post's edge), not a window
RTB_API void RTB_SetIndoorSlit(float width)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_indoorCap[3] = std::isfinite(width) ? (std::max)(width, 0.0f) : 0.0f;
}

// 0.9.74: the sun's colour (Unity light colour x intensity): the sky round the sun and, with the sun low, the horizon on its
// side take its hue (the light scattered forward there is the sun's own, through the same air)
RTB_API void RTB_SetSkySunHue(float r, float g, float b)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    const float luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;
    if (!(std::isfinite(luma) && luma > 1e-4f && r >= 0.0f && g >= 0.0f && b >= 0.0f))
    {
        g_skySunHue[0] = g_skySunHue[1] = g_skySunHue[2] = 1.0f;
        g_skySunHue[3] = 0.0f;
        return;
    }
    g_skySunHue[0] = std::min(r / luma, 4.0f);
    g_skySunHue[1] = std::min(g / luma, 4.0f);
    g_skySunHue[2] = std::min(b / luma, 4.0f);
    g_skySunHue[3] = 1.0f;
}

// 0.8.5: what the bounces see of the room: its own colours (the texture copies times the tint: 1) or the one reflectance
// for everything (0), and a scale for those colours
RTB_API void RTB_SetBounceMaterial(int realColours, float scale)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_bounceMaterial[0] = realColours != 0 ? 1.0f : 0.0f;
    g_bounceMaterial[1] = std::isfinite(scale) ? std::min(std::max(scale, 0.0f), 2.0f) : 1.0f;
}

// 0.8.3: the indirect light's rays (and their shadow rays) pass see-through geometry (hair cards, lace) instead of reading
// its texture at every card: 1 on (the default), 0 off
RTB_API void RTB_SetGIThroughAlpha(int through)
{
    g_giThroughAlpha = through != 0;
}

// 0.8.2: the GPU time of each step of the last traced frame (ms, -1 unknown): shadows, occlusion, indirect light (0.8.4),
// history, filter, preview
RTB_API void RTB_GetPassMs(float* six)
{
    // 0.9.1: the six of before (shadows, occlusion, indirect, history, filter, preview); RTB_GetPassMs8 has them all
    static const int order[6] = {0, 1, 3, 5, 6, 7};
    if (six)
        for (int i = 0; i < 6; i++)
            six[i] = g_passMs[order[i]].load();
}

// 0.9.1: shadows, occlusion, indirect, reflections, history, filter, preview (ms of the last traced frame, -1 unknown)
RTB_API void RTB_GetPassMs7(float* seven)
{
    static const int order[7] = {0, 1, 3, 4, 5, 6, 7};
    if (seven)
        for (int i = 0; i < 7; i++)
            seven[i] = g_passMs[order[i]].load();
}

// 0.9.2: shadows, occlusion, probes, indirect, reflections, history, filter, preview
RTB_API void RTB_GetPassMs8(float* eight)
{
    if (eight)
        for (int i = 0; i < 8; i++)
            eight[i] = g_passMs[i].load();
}

// 0.9.2: the probe volume (every bounce): on, the cell its first probe sits in (world cell coordinates: cell x spacing), the
// spacing (m), how much of last frame each probe keeps (0.9 - 0.99)
// 0.10.32: enabled 2: the probes from the third bounce (the indirect light traces the second)
RTB_API void RTB_SetProbeVolume(int enabled, float spacing, int baseX, int baseY, int baseZ, float hysteresis)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_probesOn = enabled != 0;
    g_probesThird = enabled >= 2;
    g_probeSpacing = std::isfinite(spacing) ? std::min(std::max(spacing, 0.25f), 8.0f) : 1.25f;
    g_probeBase[0] = std::min(std::max(baseX, -100000), 100000);
    g_probeBase[1] = std::min(std::max(baseY, -100000), 100000);
    g_probeBase[2] = std::min(std::max(baseZ, -100000), 100000);
    g_probeHysteresis = std::isfinite(hysteresis) ? std::min(std::max(hysteresis, 0.5f), 0.995f) : 0.97f;
}

// 0.9.1: ray-traced reflections: on, the least smoothness a surface needs to get them, how bright the sky seen in them is,
// the most frames a rough reflection averages (a mirror-like one far fewer)
RTB_API void RTB_SetReflections(int enabled, float leastSmoothness, float sky, float maxFrames)
{
    g_reflEnabled = enabled != 0;
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_reflection[1] = std::isfinite(leastSmoothness) ? std::min(std::max(leastSmoothness, 0.0f), 1.0f) : 0.15f;
    g_reflection[2] = std::isfinite(sky) ? std::min(std::max(sky, 0.0f), 4.0f) : 1.0f;
    g_reflection[3] = std::isfinite(maxFrames) ? std::min(std::max(maxFrames, 2.0f), 32.0f) : 12.0f;
}

// 0.9.4: the water surfaces (up to 4: min x, min z, max x, max z, height each) and their smoothness: the reflection rays
// meet them in front of what the depth holds (water is drawn after the depth, see-through)
RTB_API void RTB_SetWater(int count, const float* fives, float smoothness)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_waterCount = 0;
    for (int i = 0; i < std::min(std::max(count, 0), 4) && fives; i++)
    {
        bool ok = true;
        for (int c = 0; c < 5; c++)
            ok = ok && std::isfinite(fives[i * 5 + c]);
        if (!ok || fives[i * 5 + 2] <= fives[i * 5] || fives[i * 5 + 3] <= fives[i * 5 + 1])
            continue;
        for (int c = 0; c < 5; c++)
            g_water[g_waterCount][c] = fives[i * 5 + c];
        g_waterCount++;
    }
    g_waterSmoothness = std::isfinite(smoothness) ? std::min(std::max(smoothness, 0.0f), 1.0f) : 0.97f;
}

// 2026-12-13: the wind over the water (m/s; 0: one smoothness for all, RTB_SetWater's). With it the reflection rays take a
// roughness of each pixel's own: only the waves shorter than the pixel's footprint (RtShaders.hlsl WaterAlphaAt)
RTB_API void RTB_SetWaterWind(float wind)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_waterWind = std::isfinite(wind) ? std::min(std::max(wind, 0.0f), 30.0f) : 0.0f;
}

// 2026-12-13: the water's waves this frame (RtShaders.hlsl WaterWaveSlope, RoomWater the same): the time they run by (Unity's level
// time, the shaders' _Time.y) and the wind's direction over the water
RTB_API void RTB_SetWaterWave(float time, float dirX, float dirZ, float reference)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    float len = std::sqrt(dirX * dirX + dirZ * dirZ);
    g_waterWave[0] = std::isfinite(time) ? time : 0.0f;
    g_waterWave[1] = std::isfinite(len) && len > 1e-6f ? dirX / len : 0.8f;
    g_waterWave[2] = std::isfinite(len) && len > 1e-6f ? dirZ / len : 0.6f;
    // bit 0 [Debug] Water reference by total slope, bits 1 - 4 the surfaces with the spectrum's waves (RtShaders.hlsl WaterWave.w)
    g_waterWave[3] = std::isfinite(reference) ? std::min(std::max(reference, 0.0f), 31.0f) : 0.0f;
}

// 0.9.47: the debug view the shaders show (_KKSU_RoomDebug.x); 7 makes the reflection pass write what its primary ray met
RTB_API void RTB_SetDebugView(int view)
{
    g_debugView = view >= 0 && view < 32 ? view : 0;
}

// 0.10.13: the air's light: on, the open air's scattering coefficient (1/m), indoors' (dust), the phase's anisotropy g
// 0.10.18: measurement switches: whether see-through surfaces (leaves, glass) let light through (0: they block)
RTB_API void RTB_SetPassThrough(int on)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_perfParams[0] = on != 0 ? 1.0f : 0.0f;
}

// 0.10.34: a lamp's own glass (a glowing piece within 1.5 m of a point or spot light) glows only: the bounces leave it out
RTB_API void RTB_SetLampGlass(int glowOnly)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_lampGlassGlowOnly = glowOnly != 0;
}

// 2026-11-13: light through glass, paper and leaves taken once and everywhere: bit 1 ReSTIR DI's visibility reuse keeps only
// occluded-or-not (the share that gets through is taken where the light is drawn), bit 2 the indirect light's shadow rays
// (RoomDirect at its hits, the occlusion) pass those sheets by their share instead of stopping at them
RTB_API void RTB_SetLightThroughSheets(int bits)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_manyFilterParams[3] = static_cast<float>(bits & 3);
}

// the glowing pieces' direct light averaged longer (g_steadyDirect)
RTB_API void RTB_SetSteadyDirect(int on)
{
    g_steadyDirect.store(on != 0 ? 1 : 0);
}

// the glossy reflections held steadier, by parts (g_steadyReflections)
RTB_API void RTB_SetSteadyReflections(int parts)
{
    g_steadyReflections.store(parts & 15);
}

// 2026-12-16: the indirect light held steadier (g_steadyIndirect)
RTB_API void RTB_SetSteadyIndirect(int on)
{
    g_steadyIndirect.store(on != 0 ? 1 : 0);
}

// 2026-12-16: surfaces with little history (g_freshHelp)
RTB_API void RTB_SetFreshHelp(int on)
{
    g_freshHelp.store(on != 0 ? 1 : 0);
}

// 2026-12-16: last frame's light read between its texels (g_historyBetween)
RTB_API void RTB_SetHistoryBetween(int on)
{
    g_historyBetween.store(on != 0 ? 1 : 0);
}

// 2026-11-17: the indirect light's spatial reuse, a neighbour's point hidden from here (g_giReuseHidden: 0 - 3)
RTB_API void RTB_SetGIReuseHidden(int mode)
{
    g_giReuseHidden.store(mode < 0 ? 0 : (mode > 3 ? 3 : mode));
}

// 2026-11-13: the indirect light's hits reflect the light they sample with their own specular lobe (GGX, as the reference
// path tracer's RefBrdf) besides their diffuse colour
RTB_API void RTB_SetGlossyBounce(int on)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_glossyBounce = on != 0;
}

// 0.10.21: glowing surfaces as lights: on, candidates per texel (1 - 32)
RTB_API void RTB_SetEmitters(int on, int candidates)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_emitterParams[1] = on != 0 ? 1.0f : 0.0f;
    g_emitterParams[2] = static_cast<float>((std::min)((std::max)(candidates, 1), 32));
}

// 2026-11-11 (the panel's shadow softness): the sun's disc and the lamps' size the shadow rays aim over, as a
// factor (1: the sun's real 0.53 degrees, the lamps as their fittings give them); wider is softer, 0.25 - 4
// 2026-11-11 (M1): the reduced-size steps' scale (occlusion, indirect light, reflections, the air, lights 4 - 15, the skin's
// light through): 2 half the screen, 3 a third, 4 a quarter. The targets are made again at the next frame; RTB_GetRayScale
// gives the scale they have
RTB_API void RTB_SetRayScale(int scale)
{
    g_rtScale = std::min(std::max(scale, 2), 4);
}

RTB_API int RTB_GetRayScale()
{
    return g_aoWidth > 0 ? g_rtScaleApplied.load() : g_rtScale.load();
}

RTB_API void RTB_SetLightSize(float scale)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_manyFilterParams[2] = std::isfinite(scale) ? (std::min)((std::max)(scale, 0.25f), 4.0f) : 1.0f;
}

// 0.10.20: the soft shadows' extra rays where the first two disagree (a penumbra), 2 - 30
RTB_API void RTB_SetPenumbraRays(int rays)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_perfParams[1] = static_cast<float>((std::min)((std::max)(rays, 2), 30));
}

// 0.10.29: lights 4 - 15 direct (ManyLightRayGen; off: they stay with the indirect light)
RTB_API void RTB_SetManyLights(int on)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_emitterParams[3] = on != 0 ? 1.0f : 0.0f;
}

// 0.10.53: ReSTIR DI for lights 4 - 15 and the glowing pieces: on, the history's cap (M), neighbours, their reach (texels)
RTB_API void RTB_SetDI(int on, float history, int neighbours, float reach)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_diParams[0] = on != 0 ? 1.0f : 0.0f;
    g_diParams[1] = std::isfinite(history) ? (std::min)((std::max)(history, 1.0f), 64.0f) : 20.0f;
    g_diParams[2] = static_cast<float>((std::min)((std::max)(neighbours, 0), 8));
    g_diParams[3] = std::isfinite(reach) ? (std::min)((std::max)(reach, 1.0f), 64.0f) : 12.0f;
}

// 0.10.57: the filter radius of lights 4 - 15 and the glowing pieces (half-size texels): on the room, on a character
RTB_API void RTB_SetManyFilter(float room, float character)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_manyFilterParams[0] = std::isfinite(room) ? (std::min)((std::max)(room, 0.5f), 8.0f) : 3.5f;
    g_manyFilterParams[1] = std::isfinite(character) ? (std::min)((std::max)(character, 0.5f), 12.0f) : 6.0f;
}

// stage 2 (the skin line): the light through thin skin: on, the diffuse mean free path per channel (mm, 1 / the transport
// coefficient)
RTB_API void RTB_SetSkinTransmission(int on, float dRed, float dGreen, float dBlue)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_skinParams[0] = on != 0 ? 1.0f : 0.0f;
    g_skinParams[1] = std::isfinite(dRed) ? (std::max)(dRed, 1e-3f) : 3.67f;
    g_skinParams[2] = std::isfinite(dGreen) ? (std::max)(dGreen, 1e-3f) : 1.37f;
    g_skinParams[3] = std::isfinite(dBlue) ? (std::max)(dBlue, 1e-3f) : 0.68f;
}

// stage 2: the slab diffusion's depths per channel (mm): where the light first scatters (z0 = 1 / the reduced extinction)
// and the extrapolated boundary (zb = 2 A D)
// stage 2 (2026-11-12): the lips' and the mucosa's slab optics for the light through thin skin, 24 floats: per tissue mfp, z0, zb
// (mm, xyz) with w 1 where measured
RTB_API void RTB_SetSkinTissues(const float* values, int count)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    for (int i = 0; i < 24; i++)
        g_skinTissues[i] = values && i < count && std::isfinite(values[i]) ? values[i] : 0.0f;
}

RTB_API void RTB_SetSkinSlab(float z0Red, float z0Green, float z0Blue, float zbRed, float zbGreen, float zbBlue, float parts, float crease)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    const float in[6] = {z0Red, z0Green, z0Blue, zbRed, zbGreen, zbBlue};
    const float fallback[6] = {1.30f, 0.95f, 0.67f, 2.81f, 2.06f, 1.46f};
    for (int c = 0; c < 6; c++)
        g_skinSlab[c < 3 ? c : c + 1] = std::isfinite(in[c]) ? (std::max)(in[c], 1e-3f) : fallback[c];
    g_skinSlab[3] = std::isfinite(parts) ? parts : 0.0f; // 2026-11-12: skin debug views 21 / 22, one part of the light through
    g_skinSlab[7] = crease > 0.5f ? 1.0f : 0.0f;          // 2026-11-13: the crease's enclosure rays (SkinTransmissionRayGen phase 5)
}

// 2026-12-13 (the skin line): the subsurface scattering traced: on, the Christensen-Burley shape distance d per channel (mm)
RTB_API void RTB_SetSkinScatter(int on, float dRed, float dGreen, float dBlue)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    bool fine = std::isfinite(dRed) && std::isfinite(dGreen) && std::isfinite(dBlue) && dRed > 0.0f && dGreen > 0.0f && dBlue > 0.0f;
    g_skinScatter[0] = on != 0 && fine ? 1.0f : 0.0f;
    g_skinScatter[1] = fine ? dRed : 0.0f;
    g_skinScatter[2] = fine ? dGreen : 0.0f;
    g_skinScatter[3] = fine ? dBlue : 0.0f;
}

// its half-size texture for the unified shaders (rgb the lights' irradiance scattered under the skin, as the lights' own
// values; a 1 where skin was found)
RTB_API void* RTB_GetSkinScatterView(int* width, int* height)
{
    if (width)
        *width = g_skinScatterWidth.load();
    if (height)
        *height = g_skinScatterHeight.load();
    return g_skinScatterSrv.load();
}

// stage 2: its half-size texture for the unified shaders (rgb the light through, a 1 where a character was met)
RTB_API void* RTB_GetSkinTransmissionView(int* width, int* height)
{
    if (width)
        *width = g_skinTransWidth.load();
    if (height)
        *height = g_skinTransHeight.load();
    return g_skinTransSrv.load();
}

// 0.10.29: their texture for the unified shaders (twice as wide: the right half where the light comes from), the size of
// the left half
RTB_API void* RTB_GetManyLightView(int* width, int* height)
{
    if (width)
        *width = g_manyWidth.load();
    if (height)
        *height = g_manyHeight.load();
    return g_manySrv.load();
}

// 0.10.28: the reference path tracer (in place of the air's light: the film curve pass draws it instead of the picture)
// 0.10.31: on 0 off, else 1 + the bounces kept (1: the first hit's lights only; 6: five bounces)
RTB_API void RTB_SetReference(int on)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_perfParams[2] = on > 0 ? static_cast<float>(on < 63 ? on : 63) : 0.0f; // 0.10.33: + 8 x what is left out
}

// 0.10.16: the cloud layer (KKSUClouds.cginc), 12 floats: (coverage, height, drift x, drift z), (size, depth (m),
// shadows, on), (the sun's light rgb, set); null or on 0: none
RTB_API void RTB_SetClouds(const float* values)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    for (int r = 0; r < 3; r++)
        for (int c = 0; c < 4; c++)
        {
            float v = values ? values[r * 4 + c] : 0.0f;
            g_cloudParams[r][c] = std::isfinite(v) ? v : 0.0f;
        }
}

// 0.10.15: ReSTIR GI: on, the history's cap (frames of samples), the neighbours reused and how far (half-size texels)
RTB_API void RTB_SetReSTIR(int on, float history, int neighbours, float reach)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_restirParams[0] = on != 0 ? 1.0f : 0.0f;
    g_restirParams[1] = std::isfinite(history) ? (std::min)((std::max)(history, 0.0f), 64.0f) : 8.0f;
    g_restirParams[2] = static_cast<float>((std::min)((std::max)(neighbours, 0), 8));
    g_restirParams[3] = std::isfinite(reach) ? (std::min)((std::max)(reach, 1.0f), 64.0f) : 12.0f;
}

RTB_API void RTB_SetFog(int on, float outdoors, float indoors, float g)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    // 2026-12-13: 2 the sky's light without its occlusion ([Debug], as before); 2026-12-15: 3 no sky's light in the air (the
    // studio's ambient colours are no sky)
    g_fogParams[0] = on == 3 ? 3.0f : on == 2 ? 2.0f : on != 0 ? 1.0f : 0.0f;
    g_fogParams[1] = std::isfinite(outdoors) ? (std::min)((std::max)(outdoors, 0.0f), 0.1f) : 0.0f;
    g_fogParams[2] = std::isfinite(indoors) ? (std::min)((std::max)(indoors, 0.0f), 0.1f) : 0.0f;
    g_fogParams[3] = std::isfinite(g) ? (std::min)((std::max)(g, 0.0f), 0.95f) : 0.6f;
}

// 0.10.13: the air's light for Unity (RGBA16F, half size: rgb what the air sends to the camera, a what gets through), null
// while none
RTB_API void* RTB_GetFogView(int* width, int* height)
{
    if (width)
        *width = g_fogWidth.load();
    if (height)
        *height = g_fogHeight.load();
    return g_fogSrv.load();
}

// 0.9.1: the reflections for Unity (RGBA16F, half the depth's size; a 1 where there is one), null while none
RTB_API void* RTB_GetReflectionView(int* width, int* height)
{
    if (width)
        *width = g_reflWidth.load();
    if (height)
        *height = g_reflHeight.load();
    return g_reflSrv.load();
}

// 0.9.1: a material's surface for the rays: Standard's smoothness and metallic (reflections), and how much light passes it
// (0 none: glass, leaves let some through). Returns 0, or -1 when rejected.
RTB_API int RTB_SetMaterialSurface(int id, float smoothness, float metallic, float transmission)
{
    if (id == 0 || !std::isfinite(smoothness) || !std::isfinite(metallic) || !std::isfinite(transmission))
        return -1;
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    SceneMaterial& material = g_materials[id];
    material.smoothness = std::min(std::max(smoothness, 0.0f), 1.0f);
    material.metallic = std::min(std::max(metallic, 0.0f), 1.0f);
    material.transmission = std::min(std::max(transmission, 0.0f), 0.98f);
    return 0;
}

// 0.9.45: a material's parts (an atlas holding several materials), at most 15, 12 floats each: the texture rect (u0 v0 u1
// v1, after _MainTex_ST, wrapped), the colour range in it (sRGB luminance min / max, blue minus red min / max), its optics
// (smoothness on the side the mesh's normal faces, metallic or -1 to keep, transmission, smoothness on the back side or -1
// for the same). count 0 removes them. Returns 0, or -1 when rejected.
RTB_API int RTB_SetMaterialParts(int id, int count, const float* twelves)
{
    if (id == 0 || count < 0 || count > 15 || (count > 0 && !twelves))
        return -1;
    for (int i = 0; i < count * 12; i++)
        if (!std::isfinite(twelves[i]))
            return -1;
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    SceneMaterial& material = g_materials[id];
    material.parts.assign(twelves, twelves + count * 12);
    return 0;
}

// 0.9.1: a room material cut out by its main texture's alpha (leaves, fences, lace): after RTB_SetRoomMaterial, which sent
// the texture. Returns 0, or -1 when rejected.
RTB_API int RTB_SetRoomAlpha(int id, float cutoff)
{
    if (id == 0 || !std::isfinite(cutoff))
        return -1;
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    auto it = g_materials.find(id);
    if (it == g_materials.end() || !it->second.texture)
        return -1;
    it->second.alphaTest = true;
    it->second.alphaSource = 0;
    it->second.cutoff = std::min(std::max(cutoff, 0.0f), 1.0f);
    it->second.alphaScale = 1.0f;
    return 0;
}

// 0.8.0: unified ray-traced lighting: every light in RTB_SetRoomLights lights everything (the first four with ray-traced
// shadows per pixel, RTB_GetLightMaskView), and the rays see every surface with one reflectance, lit by those lights and the
// bounces only (no fixed ambient)
RTB_API void RTB_SetUnified(int enabled, float albedo, float exposure, float keyOnRoom)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_unified = enabled != 0;
    g_unifiedAlbedo = std::isfinite(albedo) ? std::min(std::max(albedo, 0.0f), 0.95f) : 0.6f;
    g_unifiedExposure = std::isfinite(exposure) ? std::min(std::max(exposure, 0.0f), 8.0f) : 1.0f;
    g_keyOnRoom = std::isfinite(keyOnRoom) ? std::min(std::max(keyOnRoom, 0.0f), 4.0f) : 0.0f;
}

// 0.8.7: geometric light rules. What blocks the key light's shadow-mask ray (the shadow Unity's own shaders get for the
// light they treat as the sun): 0 characters only (the camera's studio light), else instance-mask bits (a light of the map)
RTB_API void RTB_SetKeyBlockers(int blockers)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_keyBlockers = blockers >= 0 && blockers <= 255 ? blockers : 0;
}

// 0.8.7: up to four points on the characters (xyz each); every frame one ray from each towards each light (characters
// left out, the ray starts inside one) tells how much of each light reaches them (RTB_GetLightReach)
RTB_API void RTB_SetLightProbes(int count, const float* xyz)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_probeCount = 0;
    if (count <= 0 || !xyz || !Finite(xyz, std::min(count, 4) * 3))
        return;
    g_probeCount = std::min(count, 4);
    for (int i = 0; i < g_probeCount; i++)
        for (int c = 0; c < 3; c++)
            g_probes[i][c] = xyz[i * 3 + c];
}

// 0.9.2: per probe (as RTB_SetLightProbes sent them) and light 0 - 3, how much of the light reaches it (0..1)
RTB_API void RTB_GetProbeReach(float* sixteen)
{
    if (sixteen)
        for (int i = 0; i < 16; i++)
            sixteen[i] = g_probeReach[i].load();
}

// 0.8.7: per light of the list (8), the share of the probes that saw it a few frames ago (0..1), -1 unknown
RTB_API void RTB_GetLightReach(float* eight)
{
    if (eight)
        for (int i = 0; i < 8; i++)
            eight[i] = g_lightReach[i].load();
}

// 0.8.0: the main lights' visibility for Unity (RGBA8: r g b a = light 0 - 3, 1 lit; the depth's size and rows), null while none
RTB_API void* RTB_GetLightMaskView(int* width, int* height)
{
    if (width)
        *width = g_lightMaskWidth.load();
    if (height)
        *height = g_lightMaskHeight.load();
    return g_lightMaskSrv.load();
}

// 0.7.2: how much of the room's average indirect light feeds back into what rays see of the room (0 = one bounce)
RTB_API void RTB_SetBounceFeedback(float feedback)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_bounceFeedback = std::isfinite(feedback) ? std::min(std::max(feedback, 0.0f), 1.0f) : 0.0f;
}

// 0.7.2: the room's average indirect light on screen (rgb); 0 while there is none yet
RTB_API int RTB_GetBounceAverage(float* rgb)
{
    const bool valid = g_bounceValid.load();
    if (rgb)
        for (int i = 0; i < 3; i++)
            rgb[i] = valid ? g_bounceAverage[i].load() : 0.0f;
    return valid ? 1 : 0;
}

// 2026-11-12: the characters' average indirect light on screen (rgb, as RTB_GetBounceAverage the room's); 0 while too few of
// their texels are on screen
RTB_API int RTB_GetCharacterIndirect(float* rgb)
{
    const bool valid = g_charaIndirectValid.load();
    if (rgb)
        for (int i = 0; i < 3; i++)
            rgb[i] = valid ? g_charaIndirect[i].load() : 0.0f;
    return valid ? 1 : 0;
}

// 2026-11-12: the light around at probe i (RTB_SetLightProbes' order) on a surface there facing the camera, from the probe
// volume (rgb, as RTB_GetCharacterIndirect); 1 when known, 0 outside the volume, with probes still new or no such probe
RTB_API int RTB_GetProbeAround(int probe, float* rgb)
{
    if (probe < 0 || probe >= 4)
        return 0;
    const bool valid = g_probeAroundValid[probe].load();
    if (rgb)
        for (int i = 0; i < 3; i++)
            rgb[i] = valid ? g_probeAround[probe][i].load() : 0.0f;
    return valid ? 1 : 0;
}

// 2026-12-15: the light of the place the camera stands in, from the probe volume, all around (rgb, as RTB_GetProbeAround's
// units), and how much of lights 0 - 3 reaches the camera (0 - 1 each). 2 this frame's, 1 an earlier frame's, 0 unknown
RTB_API float RTB_GetPlaceMost()
{
    return g_placeLightValid.load() ? g_placeMost.load() : 0.0f;
}

RTB_API int RTB_GetPlaceLight(float* rgb, float* reach4)
{
    const bool valid = g_placeLightValid.load();
    if (rgb)
        for (int i = 0; i < 3; i++)
            rgb[i] = valid ? g_placeLight[i].load() : 0.0f;
    if (reach4)
        for (int i = 0; i < 4; i++)
            reach4[i] = valid ? g_placeReach[i].load() : 0.0f;
    return !valid ? 0 : g_placeLightFresh.load() ? 2 : 1;
}

// 0.7.1: a mesh's Unity layer (which room lights reach it)
RTB_API int RTB_SetMeshLayer(int id, int layer)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    auto mesh = g_scene.find(id);
    if (mesh == g_scene.end())
        mesh = g_scene.emplace(id, SceneMesh()).first; // 0.8.1: a mesh still being read from the GPU keeps it
    mesh->second.layer = layer & 31;
    return 0;
}

// 0.6.6: the indirect light for Unity (RGBA16F, half the depth's size), as RTB_GetAOView
RTB_API void* RTB_GetGIView(int* width, int* height, unsigned* traces)
{
    if (width)
        *width = g_giWidth.load();
    if (height)
        *height = g_giHeight.load();
    if (traces)
        *traces = g_giTraces.load();
    return g_giSrv.load();
}

// 0.6.6: colour copies, lightmap copies made, copies that failed
RTB_API void RTB_GetCopyStats(unsigned* colors, unsigned* lightmaps, unsigned* failures)
{
    if (colors)
        *colors = g_colorCopies.load();
    if (lightmaps)
        *lightmaps = g_lightmapCopies.load();
    if (failures)
        *failures = g_copyFailures.load();
}

// how many room meshes were read from the GPU, failed, and how many times the room occlusion was composited
RTB_API void RTB_GetRoomStats(unsigned* readsDone, unsigned* readsFailed, unsigned* composites)
{
    if (readsDone)
        *readsDone = g_gpuReadsDone.load();
    if (readsFailed)
        *readsFailed = g_gpuReadsFailed.load();
    if (composites)
        *composites = g_roomComposites.load();
}

// 0.6.4: how dark the characters' ray-traced shadow from the key light makes the room (0 = off)
RTB_API void RTB_SetRoomShadow(float strength)
{
    g_roomShadowStrength = std::isfinite(strength) ? std::min(std::max(strength, 0.0f), 1.0f) : 0.0f;
}

// 0.6.3: how strongly the room's occlusion darkens the room in the camera's image (0 = off)
RTB_API void RTB_SetRoomAO(float strength)
{
    g_roomAOStrength = std::isfinite(strength) ? std::min(std::max(strength, 0.0f), 1.0f) : 0.0f;
}

// 0.3.3. A mesh's submeshes and uv0, after RTB_SetMesh: ranges = first index, index count per submesh (into the index
// list RTB_SetMesh got), materials = the RTB_SetMaterial id each is drawn with (0 = none). uvs: u v per vertex, or null
// to keep the previous ones. count 0 forgets the submeshes (one opaque geometry). Returns 0, or -1 when rejected.
RTB_API int RTB_SetMeshSurfaces(int id, const float* uvs, int vertexCount, const int* ranges, const int* materials, int count)
{
    if (count < 0 || count > MaxSurfaces || (count > 0 && (!ranges || !materials)))
        return -1;
    if (uvs && (vertexCount <= 0 || vertexCount > MaxVertices || !Finite(uvs, vertexCount * 2)))
        return -1;
    auto surfaces = std::make_shared<std::vector<Surface>>();
    for (int i = 0; i < count; i++)
    {
        if (ranges[i * 2] < 0 || ranges[i * 2 + 1] < 3 || ranges[i * 2 + 1] % 3 != 0)
            return -1;
        Surface s;
        s.firstIndex = static_cast<uint32_t>(ranges[i * 2]);
        s.indexCount = static_cast<uint32_t>(ranges[i * 2 + 1]);
        s.material = materials[i];
        surfaces->push_back(s);
    }
    std::shared_ptr<const std::vector<float>> uvCopy =
        uvs ? std::make_shared<const std::vector<float>>(uvs, uvs + static_cast<size_t>(vertexCount) * 2) : nullptr;

    std::lock_guard<std::mutex> lock(g_sceneMutex);
    auto it = g_scene.find(id);
    if (it == g_scene.end())
        return -1;
    SceneMesh& mesh = it->second;
    if (uvCopy && mesh.vertices && mesh.vertices->size() / 3 != static_cast<size_t>(vertexCount))
        return -1;
    if (mesh.indices)
        for (const Surface& s : *surfaces)
            if (static_cast<uint64_t>(s.firstIndex) + s.indexCount > mesh.indices->size())
                return -1;
    if (uvCopy)
    {
        mesh.uvs = std::move(uvCopy);
        mesh.uvVersion++;
    }
    mesh.surfaces = count > 0 ? std::shared_ptr<const std::vector<Surface>>(std::move(surfaces)) : nullptr;
    return 0;
}

// 0.9.56: memory: mb4 = this process's video memory in use, its budget, its system (non-local) memory in use by the GPU, its
// budget (MB); counts3 = resources waiting for release, meshes the bridge holds, texture copies. Returns 0, -1 without device.
RTB_API int RTB_GetMemoryStats(double* mb4, int* counts3)
{
    if (counts3)
    {
        counts3[0] = g_memGarbage.load();
        counts3[1] = g_memMeshes.load();
        counts3[2] = g_memTextures.load();
    }
    std::lock_guard<std::mutex> lock(g_memoryMutex);
    if (!g_memoryAdapter)
        return -1;
    DXGI_QUERY_VIDEO_MEMORY_INFO local = {}, system = {};
    if (FAILED(g_memoryAdapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &local)) ||
        FAILED(g_memoryAdapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_NON_LOCAL, &system)))
        return -1;
    if (mb4)
    {
        mb4[0] = local.CurrentUsage / 1048576.0;
        mb4[1] = local.Budget / 1048576.0;
        mb4[2] = system.CurrentUsage / 1048576.0;
        mb4[3] = system.Budget / 1048576.0;
    }
    return 0;
}

// 2026-11-13 (VRAM line): DXGI's local and non-local figures read at one moment through two adapter objects: mb8[0..3] through
// the adapter of Unity's D3D11 device (used, budget, non-local used, non-local budget; MB), mb8[4..7] through the bridge's own
// (what RTB_GetMemoryStats reports). An adapter not known yet reads -1. Returns 0.
RTB_API int RTB_GetMemoryStatsBoth(double* mb8)
{
    if (!mb8)
        return -1;
    std::lock_guard<std::mutex> lock(g_memoryMutex);
    IDXGIAdapter3* adapters[2] = {g_memoryAdapter11.Get(), g_memoryAdapter.Get()};
    for (int i = 0; i < 2; i++)
    {
        DXGI_QUERY_VIDEO_MEMORY_INFO local = {}, system = {};
        const bool known = adapters[i] && SUCCEEDED(adapters[i]->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &local)) &&
                           SUCCEEDED(adapters[i]->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_NON_LOCAL, &system));
        mb8[i * 4 + 0] = known ? local.CurrentUsage / 1048576.0 : -1.0;
        mb8[i * 4 + 1] = known ? local.Budget / 1048576.0 : -1.0;
        mb8[i * 4 + 2] = known ? system.CurrentUsage / 1048576.0 : -1.0;
        mb8[i * 4 + 3] = known ? system.Budget / 1048576.0 : -1.0;
    }
    return 0;
}

// 0.10.67 (the performance probe): the bridge's own memory by module (MiB, LedgerCategory order: full-size targets, half-size
// targets, reservoirs, skin, fixed, acceleration structures, micromaps, skinning, texture copies, views kept after a resize,
// waiting release, liquid, system memory), at most count of them; counts4 = meshes, texture copies, kept views, waiting
// resources. Returns the seconds since they were counted (-1: not yet; counted every two seconds while frames are traced).
RTB_API double RTB_GetMemoryLedger(double* mb, int count, int* counts4)
{
    std::lock_guard<std::mutex> lock(g_ledgerMutex);
    if (g_ledgerAt == 0)
        return -1.0;
    if (mb)
        for (int i = 0; i < std::min(count, static_cast<int>(LedgerCount)); i++)
            mb[i] = g_ledgerMb[i];
    if (counts4)
        for (int i = 0; i < 4; i++)
            counts4[i] = g_ledgerCounts[i];
    return static_cast<double>(GetTickCount64() - g_ledgerAt) / 1000.0;
}

// 0.10.67: another module's own video memory into the ledger (category as above; delta bytes, + made, - released)
RTB_API void RTB_TrackMemory(int category, long long deltaBytes)
{
    if (category >= 0 && category < static_cast<int>(LedgerCount))
        g_ledgerExternal[category] += deltaBytes;
}

// 0.10.67: the GPU time of every step of the last traced frame (ms, -1 unknown): builds, (0.10.68) liquid, shadows, occlusion, probes, indirect,
// reflections, the air's light (or the reference), lights 4 - 15 with ReSTIR DI, the skin's light through, history, filter,
// preview; at most count of them
RTB_API void RTB_GetStepMs(float* ms, int count)
{
    if (ms)
        for (int i = 0; i < std::min(count, StepCount); i++)
            ms[i] = g_stepMs[i].load();
}

// 0.10.71 (probe v3): the render thread's CPU time in the bridge's frame / trace events since the last call, as pairs (mean ms
// per event, largest) for: the whole event, GPU mesh reads, texture copies, skinning, meshes (uploads, normals, builds); then
// the meshes and texture copies the last frame left for later (the new-work budget), the normals queued on the workers and
// the GPU mesh reads in flight. At most count values. Returns the events counted (0: none since the last call).
// 0.10.74: what is still to be built, read without clearing anything (RTB_GetRenderThreadMs clears the probe's sums): meshes
// waiting on the new-work budget, texture copies waiting on it, smooth normals queued on the workers, GPU mesh reads in
// flight, GPU mesh reads not yet issued. The plugin's depth check waits for these to empty: a new map's rays missed what
// was not built yet and the depth copy was judged unusable (fx_minshuku4, 20261103_070857)
RTB_API int RTB_GetPendingWork(int* out, int count)
{
    if (!out || count <= 0)
        return 0;
    int queuedReads = 0;
    {
        std::lock_guard<std::mutex> lock(g_gpuReadMutex);
        queuedReads = static_cast<int>(g_gpuReads.size());
    }
    const int values[5] = {g_deferredMeshes.load(), g_deferredCopies.load(), g_normalsQueued.load(), g_readsInFlight.load(), queuedReads};
    const int n = count < 5 ? count : 5;
    for (int i = 0; i < n; i++)
        out[i] = values[i];
    return n;
}

RTB_API int RTB_GetRenderThreadMs(float* out, int count)
{
    if (!out || count <= 0)
        return 0;
    float values[PartCount * 2 + 4] = {};
    int events = 0;
    {
        std::lock_guard<std::mutex> lock(g_partMutex);
        events = g_partEvents;
        for (int p = 0; p < PartCount; p++)
        {
            values[p * 2] = events > 0 ? static_cast<float>(g_partSum[p] / events) : 0.0f;
            values[p * 2 + 1] = static_cast<float>(g_partMax[p]);
            g_partSum[p] = 0.0;
            g_partMax[p] = 0.0;
        }
        g_partEvents = 0;
    }
    values[PartCount * 2] = static_cast<float>(g_deferredMeshes.load());
    values[PartCount * 2 + 1] = static_cast<float>(g_deferredCopies.load());
    values[PartCount * 2 + 2] = static_cast<float>(g_normalsQueued.load());
    values[PartCount * 2 + 3] = static_cast<float>(g_readsInFlight.load());
    const int n = std::min(count, static_cast<int>(PartCount * 2 + 4));
    for (int i = 0; i < n; i++)
        out[i] = values[i];
    return events;
}

// 2026-12-12 (HangDump.h): where the dumps of a lost device go (null or empty: none are written), and the folder of the last one
// (its length in characters, 0: none since the bridge's last stop; copied up to the capacity)
RTB_API void RTB_SetHangDumpFolder(const wchar_t* root)
{
    std::lock_guard<std::mutex> lock(g_hangMutex);
    g_hangRoot = root ? root : L"";
}

RTB_API int RTB_GetHangDump(wchar_t* folder, int capacity)
{
    std::lock_guard<std::mutex> lock(g_hangMutex);
    if (folder && capacity > 0)
        wcsncpy_s(folder, static_cast<size_t>(capacity), g_hangFolder.c_str(), _TRUNCATE);
    return static_cast<int>(g_hangFolder.size());
}

// 2026-12-12: what a frame with the camera and no mesh traces (g_emptyScene)
RTB_API void RTB_SetEmptyScene(int mode)
{
    g_emptyScene = std::min(std::max(mode, 0), 2);
}

// 0.10.71: the render thread's time a frame may spend on new work (copies of new textures, first builds of new meshes),
// ms (1 - 1000); the rest waits for the next frames
RTB_API void RTB_SetNewWorkBudget(float ms)
{
    if (std::isfinite(ms))
        g_newWorkBudgetMs = std::min(1000.0f, std::max(1.0f, ms));
}

// 0.10.70: the GPU time of Unity's own work per timer slot (render events 64 + 2 x slot begin / + 1 end): the mean ms per
// measured pair since the last call, -1 where none; at most count slots. Returns how many slots had data.
RTB_API int RTB_GetUnityGpuMs(float* ms, int count)
{
    std::lock_guard<std::mutex> lock(g_unityTimerMutex);
    int with = 0;
    for (int i = 0; i < std::min(count, UnityTimerSlots); i++)
    {
        const bool any = g_unityTimerCount[i] > 0;
        if (ms)
            ms[i] = any ? static_cast<float>(g_unityTimerSum[i] / g_unityTimerCount[i]) : -1.0f;
        if (any)
            with++;
        g_unityTimerSum[i] = 0.0;
        g_unityTimerCount[i] = 0;
    }
    return with;
}

// 0.9.54: the meshes the rays see with and without normals for their hits, last traced frame: stats4 = room with, room
// without, characters with, characters without; ids gets up to maxIds ids of meshes without. Returns how many ids.
RTB_API int RTB_GetNormalStats(int* stats4, int* ids, int maxIds)
{
    std::lock_guard<std::mutex> lock(g_normalMutex);
    if (stats4)
        std::copy(std::begin(g_normalStats), std::end(g_normalStats), stats4);
    const int n = std::min(static_cast<int>(g_missingNormals.size()), std::max(maxIds, 0));
    if (ids)
        for (int i = 0; i < n; i++)
            ids[i] = g_missingNormals[i];
    return ids ? n : static_cast<int>(g_missingNormals.size());
}

// 0.9.50: a mesh as the bridge holds it (read from Unity or from its own GPU buffers): world positions (x y z per vertex),
// uv0 (u v per vertex, 0 without), the index list and its submeshes (first index, index count, material id per surface).
// With null buffers: the counts only. Returns 0, or -1 while the bridge has no such mesh (not sent, or its GPU read is
// still waiting) or a buffer is too small.
RTB_API int RTB_GetMeshGeometry(int id, float* positions, float* uvs, int maxVertices, int* indices, int maxIndices, int* surfaces,
                                int maxSurfaces, int* vertexCount, int* indexCount, int* surfaceCount)
{
    std::shared_ptr<const std::vector<float>> vertices, uv;
    std::shared_ptr<const std::vector<uint32_t>> list;
    std::shared_ptr<const std::vector<Surface>> parts;
    float t[12];
    {
        std::lock_guard<std::mutex> lock(g_sceneMutex);
        auto it = g_scene.find(id);
        if (it == g_scene.end())
            return -1;
        vertices = it->second.vertices;
        uv = it->second.uvs;
        list = it->second.indices;
        parts = it->second.surfaces;
        std::copy(std::begin(it->second.transform), std::end(it->second.transform), t);
    }
    if (!vertices || !list)
        return -1;
    const int nv = static_cast<int>(vertices->size() / 3), ni = static_cast<int>(list->size());
    const int ns = parts ? static_cast<int>(parts->size()) : 0;
    if (vertexCount)
        *vertexCount = nv;
    if (indexCount)
        *indexCount = ni;
    if (surfaceCount)
        *surfaceCount = ns;
    if (!positions && !uvs && !indices && !surfaces)
        return 0;
    if (nv > maxVertices || ni > maxIndices || (surfaces && ns > maxSurfaces))
        return -1;
    const std::vector<float>& v = *vertices;
    for (int i = 0; i < nv; i++)
    {
        const float x = v[i * 3], y = v[i * 3 + 1], z = v[i * 3 + 2];
        if (positions)
        {
            positions[i * 3] = t[0] * x + t[1] * y + t[2] * z + t[3];
            positions[i * 3 + 1] = t[4] * x + t[5] * y + t[6] * z + t[7];
            positions[i * 3 + 2] = t[8] * x + t[9] * y + t[10] * z + t[11];
        }
        if (uvs)
        {
            const bool has = uv && uv->size() == static_cast<size_t>(nv) * 2;
            uvs[i * 2] = has ? (*uv)[i * 2] : 0.0f;
            uvs[i * 2 + 1] = has ? (*uv)[i * 2 + 1] : 0.0f;
        }
    }
    if (indices)
        for (int i = 0; i < ni; i++)
            indices[i] = static_cast<int>((*list)[i]);
    if (surfaces)
        for (int i = 0; i < ns; i++)
        {
            surfaces[i * 3] = static_cast<int>((*parts)[i].firstIndex);
            surfaces[i * 3 + 1] = static_cast<int>((*parts)[i].indexCount);
            surfaces[i * 3 + 2] = (*parts)[i].material;
        }
    return 0;
}

// 0.3.3. A material for shadows: texture = its main texture (Texture.GetNativeTexturePtr, an ID3D11Resource; the bridge
// keeps its own reference) and textureKey its content's identity; alphaTest 1 = texture alpha below cutoff (times
// alphaScale) lets light through; st = _MainTex_ST (scale x y, offset x y). 0.4.1: alphaSource 0 = the texture's alpha,
// 1 = Koikatsu's body mask (texture = _AlphaMask, paramA / paramB = _alpha_a / _alpha_b; the key must change with
// them). Returns 0, or -1 when rejected.
RTB_API int RTB_SetMaterial(int id, void* texture, long long textureKey, float cutoff, float alphaScale, const float* st4, int alphaTest,
                            int alphaSource, float paramA, float paramB)
{
    if (id == 0 || !st4 || !Finite(st4, 4) || !std::isfinite(cutoff) || !std::isfinite(alphaScale) || !std::isfinite(paramA) ||
        !std::isfinite(paramB) || alphaSource < 0 || alphaSource > 1)
        return -1;
    ComPtr<ID3D11Resource> reference;
    if (alphaTest && texture)
        reference = UnityResource(texture); // AddRef: Unity may release it before the render thread copies it
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    SceneMaterial& material = g_materials[id];
    if (material.texture)
        g_texturesToRelease.push_back(std::move(material.texture));
    material.texture = std::move(reference);
    material.textureKey = static_cast<uint64_t>(textureKey);
    material.cutoff = std::min(std::max(cutoff, 0.0f), 1.0f);
    material.alphaScale = std::min(std::max(alphaScale, 0.0f), 16.0f);
    memcpy(material.st, st4, sizeof(material.st));
    material.alphaTest = alphaTest != 0 && material.texture != nullptr;
    material.alphaSource = alphaSource;
    material.params[0] = paramA;
    material.params[1] = paramB;
    return 0;
}

// 0.8.6: a character material's colour for the bounces: main (its main texture) times the blend over white of params
// 0-3 (_Color), 4-7 (_Color2), 8-11 (_Color3) by mask's r, g, b (Koikatsu's colour mask; null: white), in the game's own
// values; params 12-15 the main texture's ST, 16-19 the mask's. key: the identity of all of it (a new key, a new copy).
// main null: no colour of its own (the one reflectance). Returns 0, or -1 when rejected.
RTB_API int RTB_SetMaterialColor(int id, void* main, void* mask, long long key, const float* params20)
{
    if (id == 0 || (main && (!params20 || !Finite(params20, 20))))
        return -1;
    ComPtr<ID3D11Resource> mainReference, maskReference;
    if (main)
    {
        mainReference = UnityResource(main); // AddRef: Unity may release it before the render thread copies it
        if (mask)
            maskReference = UnityResource(mask);
    }
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    SceneMaterial& material = g_materials[id];
    if (material.colorSource)
        g_texturesToRelease.push_back(std::move(material.colorSource));
    if (material.colorMask)
        g_texturesToRelease.push_back(std::move(material.colorMask));
    material.colorSource = std::move(mainReference);
    material.colorMask = std::move(maskReference);
    material.colorKey = static_cast<uint64_t>(key);
    if (main)
        memcpy(material.colorParams, params20, sizeof(material.colorParams));
    material.characterColor = material.colorSource != nullptr;
    return 0;
}

namespace
{
    void ReleaseMaterialTextures(SceneMaterial& material)
    {
        if (material.texture)
            g_texturesToRelease.push_back(std::move(material.texture));
        if (material.colorSource)
            g_texturesToRelease.push_back(std::move(material.colorSource));
        if (material.colorMask)
            g_texturesToRelease.push_back(std::move(material.colorMask));
        if (material.emissionSource)
            g_texturesToRelease.push_back(std::move(material.emissionSource));
    }
}

// 0.8.8: what a room material gives off (Standard's emission): rgb3 its colour in the game's colour space, texture its
// emission map (null: the colour alone), key that map's identity. rgb3 all 0: nothing. Returns 0, or -1 when rejected.
RTB_API int RTB_SetMaterialEmission(int id, void* texture, long long textureKey, const float* rgb3)
{
    if (id == 0 || !rgb3 || !Finite(rgb3, 3))
        return -1;
    ComPtr<ID3D11Resource> reference;
    const bool glows = rgb3[0] > 0.0f || rgb3[1] > 0.0f || rgb3[2] > 0.0f;
    if (glows && texture)
        reference = UnityResource(texture);
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    SceneMaterial& material = g_materials[id];
    if (material.emissionSource)
        g_texturesToRelease.push_back(std::move(material.emissionSource));
    material.emissionSource = std::move(reference);
    material.emissionKey = static_cast<uint64_t>(textureKey);
    for (int c = 0; c < 3; c++)
        material.emission[c] = std::min(std::max(rgb3[c], 0.0f), 64.0f);
    material.hasEmission = glows;
    return 0;
}

// 2026-12-13: of a material's glow, the share that lights the scene (bounces, the glowing surfaces listed as lights); seen whole
// (on screen, in reflections). A part drawn as its author saw it glows over the camera's exposure: as a light at that, it held
// the exposure where it was (the love hotel's glass wall x40: a room 6 stops brighter entered from a bright one)
RTB_API int RTB_SetMaterialLightShare(int id, float share)
{
    if (id == 0 || !std::isfinite(share))
        return -1;
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_materials[id].glowLightShare = std::min(std::max(share, 0.0f), 1.0e4f);
    return 0;
}

// 0.8.8: how strongly glowing surfaces light their surroundings (0 = not at all)
RTB_API void RTB_SetEmissionStrength(float strength)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    // 0.9.46: up to 10 000 (physical glows at a night's light scale)
    g_emissionStrength = std::isfinite(strength) ? std::min(std::max(strength, 0.0f), 10000.0f) : 1.0f;
}

RTB_API void RTB_RemoveMaterial(int id)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    auto it = g_materials.find(id);
    if (it == g_materials.end())
        return;
    ReleaseMaterialTextures(it->second);
    g_materials.erase(it);
}

RTB_API void RTB_ClearMaterials()
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    for (auto& entry : g_materials)
        ReleaseMaterialTextures(entry.second);
    g_materials.clear();
}

// 0.10.78: 1 = a character mesh whose submeshes all have alpha copies counts as see-through cards (MaskSceneThin: left out
// of the occlusion's, indirect light's and the liquid's rays, a saving for long hair), 0 = none does (the default)
RTB_API void RTB_SetThinCards(int on)
{
    g_thinCards = on != 0;
}

// 0.10.77: the meshes taken as see-through cards (MaskSceneThin: hair, as a rule) in the last scene built: shadow rays see
// them, the occlusion, indirect light and the liquid's rays do not. Writes up to count ids; returns how many there are
RTB_API int RTB_GetThinMeshes(int* ids, int count)
{
    std::lock_guard<std::mutex> lock(g_thinMutex);
    const int n = static_cast<int>(g_thinMeshes.size());
    if (ids)
        for (int i = 0; i < n && i < count; i++)
            ids[i] = g_thinMeshes[i];
    return n;
}

// alpha copies held, cut-out submeshes in the last frame, textures that could not be copied (since start)
RTB_API void RTB_GetAlphaStats(int* textures, int* surfaces, int* failed)
{
    if (textures)
        *textures = g_statAlphaTextures.load();
    if (surfaces)
        *surfaces = g_statAlphaSurfaces.load();
    if (failed)
        *failed = g_statAlphaFailed.load();
}

// camera: world position, and inverse(projection * worldToCamera) row-major (Unity's Camera.projectionMatrix and
// worldToCameraMatrix: OpenGL clip space, z -1..1). The preview's rays unproject each pixel through it, so they line up
// with whatever projection the game sets. Used by the preview / badge frames outside camera frames.
RTB_API void RTB_SetCamera(const float* position3, const float* invViewProj16)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    SetCameraFields(g_camera, position3, invViewProj16, nullptr, nullptr);
}

// direction from the scene towards the light (world space)
RTB_API void RTB_SetLight(float x, float y, float z)
{
    const float light[3] = {x, y, z};
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    if (Finite(light, 3))
    {
        const float length = std::sqrt(x * x + y * y + z * z);
        if (length > 1e-6f)
            for (int i = 0; i < 3; i++)
                g_camera.light[i] = light[i] / length;
    }
}

// Snapshot of this camera frame for EventTrace: every mesh as it is now, the camera (OpenGL and GPU inverse
// view-projections: GL.GetGPUProjectionMatrix(projection, false) * worldToCamera, inverted) and the light. Call it in the
// camera's onPreCull, after the frame's animation, and pass the same frame number with the command-buffer events.
// 2026-11-13: the sub-pixel jitter (screen UV, y up) super resolution puts into the matrices the next RTB_CommitFrame carries:
// the rays start where the jittered depth was drawn, and the motion vectors take the jitter back out
RTB_API void RTB_SetCameraJitter(float x, float y)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_cameraJitter[0] = std::isfinite(x) ? x : 0.0f;
    g_cameraJitter[1] = std::isfinite(y) ? y : 0.0f;
}

RTB_API int RTB_CommitFrame(int frame, const float* position3, const float* invViewProj16, const float* invGpuViewProj16, const float* light3)
{
    if (frame < 0)
        return -1;
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    Camera camera = g_camera;
    if (!SetCameraFields(camera, position3, invViewProj16, invGpuViewProj16, light3))
        return -1;
    camera.jitter[0] = g_cameraJitter[0]; // 2026-11-13: RTB_SetCameraJitter, called just before
    camera.jitter[1] = g_cameraJitter[1];
    g_camera = camera;
    Snapshot& snapshot = g_snapshots[static_cast<unsigned>(frame) % SnapshotRing];
    snapshot.frame = frame;
    snapshot.camera = camera;
    snapshot.meshes.assign(g_scene.begin(), g_scene.end());
    snapshot.palettes = g_palettes;
    return 0;
}

// the game's depth copy: a Unity RFloat render texture (GetNativeTexturePtr) the C# side blits _CameraDepthTexture
// into, and its size; null to stop the shadow pass
RTB_API void RTB_SetDepthSource(void* texture, int width, int height)
{
    std::lock_guard<std::mutex> lock(g_depthMutex);
    g_depthSource = texture;
    g_depthWidth = width;
    g_depthHeight = height;
}

// stage 2 (the skin line): the characters' smoothness per pixel (an RGHalf render texture of the camera's size: R the
// smoothness, G the distance from the camera in metres, 0 where no character's skin was drawn); null: the materials'
// smoothness alone
RTB_API void RTB_SetCharacterSmoothness(void* texture, int width, int height)
{
    std::lock_guard<std::mutex> lock(g_depthMutex);
    g_characterSmoothnessSource = texture;
    g_characterSmoothnessWidth = width;
    g_characterSmoothnessHeight = height;
}

RTB_API void RTB_SetViewParams(float shadowBrightness, float maxDistance)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    if (std::isfinite(shadowBrightness))
        g_shadowBrightness = std::min(std::max(shadowBrightness, 0.0f), 1.0f);
    if (std::isfinite(maxDistance))
        g_maxDistance = std::min(std::max(maxDistance, 1.0f), 1000.0f);
}

// normalOffset: metres per metre of distance the shadow ray starts off the surface; strength 0..1; mode 0 MIN (keep
// Unity's shadows too), 1 replace Unity's mask with the ray-traced one, 2 clear Unity's mask to lit (no shadows, no
// trace needed); preview: 0 none, 1 the coloured scene view, 2 the traced shadow mask (on frames that trace it)
RTB_API void RTB_SetShadowParams(float normalOffset, float strength, int compositeMode, int preview)
{
    {
        std::lock_guard<std::mutex> lock(g_sceneMutex);
        if (std::isfinite(normalOffset))
            g_normalOffset = std::min(std::max(normalOffset, 0.0f), 0.05f);
        if (std::isfinite(strength))
            g_shadowStrength = std::min(std::max(strength, 0.0f), 1.0f);
    }
    g_compositeMode = compositeMode == 1 || compositeMode == 2 ? compositeMode : 0;
    g_previewWanted = preview != 0;
    g_previewMask = preview == 2;
    g_previewLit = preview == 3; // 0.8.2
}

// 0.4.2: shadow rays ignore occluders closer than this to the surface (metres, 0..0.1): thin layers (a sash on tight
// clothes, clothes on skin) then stop shadowing what is right under them, at the cost of contact shadows that close
// 2026-11-14 (the second-shader line: Housaiya's face 3 L* darker since 15ec1b4?): 1 (default) every mesh with UVs takes a
// descriptor slot - its positions and smooth normals in the rays even without a texture a ray reads; 0 as before 15ec1b4
// (only meshes with a texture copy). For a same-session A/B
RTB_API void RTB_SetEveryMeshSlot(int on)
{
    g_everyMeshSlot.store(on != 0);
}

RTB_API void RTB_SetContactGap(float metres)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    if (std::isfinite(metres))
        g_contactGap = std::min(std::max(metres, 0.0f), 0.1f);
}

// 0 not initialised, 1 ready, -1 failed, 2 shut down
// 0.6.0: ray-traced ambient occlusion. enabled 0 / 1, radius in metres (0.05 - 2), rays per texel (1 - 16)
RTB_API void RTB_SetAOParams(int enabled, float radius, int rays)
{
    g_aoEnabled = enabled != 0;
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_aoRadius = std::min(std::max(radius, 0.05f), 2.0f);
    g_aoRays = std::min(std::max(rays, 1), 16);
}

// the occlusion texture for Unity (Texture2D.CreateExternalTexture, R8): its D3D11 view and size, null / 0 while there
// is none; traces = how many camera frames have traced it so far
RTB_API void* RTB_GetAOView(int* width, int* height, unsigned* traces)
{
    if (width)
        *width = g_aoWidth.load();
    if (height)
        *height = g_aoHeight.load();
    if (traces)
        *traces = g_aoTraces.load();
    return g_aoSrv.load();
}

RTB_API int RTB_GetState()
{
    return g_state.load();
}

// 2026-11-13: why the bridge last failed (FailureKind: 0 none, 1 device lost, 2 unsupported, 3 start failed, 4 failed
// running); read by the C# side when the state turns failed, to choose between a retry with a backoff and stopping for good
RTB_API int RTB_GetFailureKind()
{
    return g_failureKind.load();
}

// ID3D11ShaderResourceView* of the preview, for Texture2D.CreateExternalTexture (null until ready)
RTB_API void* RTB_GetOutputSRV()
{
    return g_outputSrv.load();
}

// ID3D11ShaderResourceView* of the badge (RTB_GetBadgeSize square, straight alpha), null until ready
RTB_API void* RTB_GetBadgeSRV()
{
    return g_badgeSrv.load();
}

RTB_API int RTB_GetBadgeSize()
{
    return static_cast<int>(BadgeSize);
}

RTB_API int RTB_GetOutputWidth()
{
    return g_width.load();
}

RTB_API int RTB_GetOutputHeight()
{
    return g_height.load();
}

// GPU time of the last measured ray dispatches (shadow mask, preview) in milliseconds, -1 before the first one
RTB_API float RTB_GetGpuMs()
{
    return g_gpuMs.load();
}

// GPU time of the last measured acceleration structure builds (bottom levels + top level) in milliseconds
RTB_API float RTB_GetBuildMs()
{
    return g_buildMs.load();
}

RTB_API unsigned long long RTB_GetFrameCount()
{
    return g_frames.load();
}

// meshes traced in the last frame (0 = test triangle), their triangles, bottom levels rebuilt
RTB_API void RTB_GetSceneStats(int* meshes, int* triangles, int* builds)
{
    if (meshes)
        *meshes = g_statMeshes.load();
    if (triangles)
        *triangles = g_statTriangles.load();
    if (builds)
        *builds = g_statBuilds.load();
}

// milestone 3 status: depth row order (-1 undecided, 0 top-down, 1 bottom-up), orientation agreements, composites drawn
RTB_API void RTB_GetShadowStats(int* bottomUp, unsigned* agreeTopDown, unsigned* agreeBottomUp, int* composites)
{
    if (bottomUp)
        *bottomUp = g_bottomUp.load();
    if (agreeTopDown)
        *agreeTopDown = g_agreeTopDown.load();
    if (agreeBottomUp)
        *agreeBottomUp = g_agreeBottomUp.load();
    if (composites)
        *composites = g_composites.load();
}

// 0.9.88 debug: the depth's row order forced (0 top-down, 1 bottom-up), -1 decided by the bridge
RTB_API void RTB_SetDepthRowsOverride(int rows)
{
    g_rowsOverride = rows < 0 ? -1 : (rows > 0 ? 1 : 0);
}

// forget the depth row order decided so far (another camera / scene): decided again from the next frames
RTB_API void RTB_ResetShadowOrientation()
{
    g_orientationGeneration++;
    g_bottomUp = -1;
    g_agreeTopDown = 0;
    g_agreeBottomUp = 0;
    g_agreeSamples = 0;
}

// is the depth copy usable: camera frames traced with shadows, and the sparse samples whose primary ray found a
// character (the agreements of RTB_GetShadowStats should then be a good share of them; ~0 = the copy holds no depth)
RTB_API void RTB_GetShadowDebug(unsigned* traces, unsigned* samples)
{
    if (traces)
        *traces = g_shadowTraces.load();
    if (samples)
        *samples = g_agreeSamples.load();
}

// next log line as UTF-8 into buffer; returns its length, or -1 when there is none
RTB_API int RTB_PopLog(char* buffer, int capacity)
{
    std::string line;
    {
        std::lock_guard<std::mutex> lock(g_textMutex);
        if (g_log.empty())
            return -1;
        line = std::move(g_log.front());
        g_log.pop_front();
    }
    return CopyText(line, buffer, capacity);
}

// one-line status (adapter, DXR tier, output size) as UTF-8
RTB_API int RTB_GetInfo(char* buffer, int capacity)
{
    std::string info;
    {
        std::lock_guard<std::mutex> lock(g_textMutex);
        info = g_info;
    }
    return CopyText(info, buffer, capacity);
}

#include "HdrLayer.h" // 2026-12-12: the HDR output layer (docs/hdr), apart from everything above: its own state and events
