// How long the driver takes to compile the ray tracing pipeline, per shader: creates the bridge's state object (same
// global root signature, hit groups and configs as RTBridge.cpp) from a DXIL library with only the ray generation
// shaders named, and times CreateStateObject. The exports are renamed with a salt so the driver's shader cache never
// answers (a new salt each run = a cold compile, as after installing a changed DLL).
//   psotime.exe <RtShaders.dxil> <salt> <group> [<group> ...]
//   group: ray generation shader names joined by '+', or "none" (misses and hit groups only), or "all"

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d12.h>
#include <dxgi1_6.h>
#include <wrl/client.h>

#include <algorithm>
#include <chrono>
#include <cstdio>
#include <thread>
#include <fstream>
#include <iterator>
#include <string>
#include <vector>

#pragma comment(lib, "d3d12.lib")
#pragma comment(lib, "dxgi.lib")

using Microsoft::WRL::ComPtr;

static const wchar_t* RayGens[] = {L"RayGen", L"BadgeRayGen", L"ShadowRayGen", L"AORayGen", L"AOTemporalRayGen", L"AOBlurRayGen",
                                   L"AOFilter2RayGen", L"AOFilter4RayGen", L"GIRayGen", L"ReflectionRayGen", L"ReflTemporalRayGen",
                                   L"ReflFilterRayGen", L"ProbeRayGen", L"ProbeStateRayGen", L"ProbeIrradianceRayGen", L"ProbeDistanceRayGen",
                                   L"LightTemporalRayGen", L"FogRayGen", L"GISpatialRayGen", L"CloudMapRayGen", L"EmitterPowerRayGen",
                                   L"EmitterCdfRayGen", L"FogFilterRayGen", L"ReferenceRayGen", L"ManyLightRayGen", L"ManyFilterRayGen",
                                   L"SkinTransmissionRayGen"};
static const wchar_t* Others[] = {L"Miss", L"ShadowMiss", L"ClosestHit", L"BadgeHit", L"SceneAnyHit"};

static ComPtr<ID3D12RootSignature> MakeRootSignature(ID3D12Device* dev)
{
    const UINT MaxAlphaTextures = 1024, MaxMeshSlots = 1024;
    const UINT HeapOutput = 0, HeapDepth = 3, HeapAORaw = 4, HeapTextures = 28, HeapMeshIndices = HeapTextures + MaxAlphaTextures,
               HeapMeshUVs = HeapMeshIndices + MaxMeshSlots, HeapMeshUV1s = HeapMeshUVs + MaxMeshSlots,
               HeapMeshPositions = HeapMeshUV1s + MaxMeshSlots, HeapProbeViews = HeapMeshPositions + MaxMeshSlots,
               HeapManyLight = HeapProbeViews + 2, HeapMotion = HeapManyLight + 3, HeapMeshPrevPositions = HeapMotion + 1,
               HeapSurfaceNormals = HeapMeshPrevPositions + MaxMeshSlots, HeapSkinTrans = HeapSurfaceNormals + 1;
    D3D12_DESCRIPTOR_RANGE r[15] = {};
    auto set = [&](int i, D3D12_DESCRIPTOR_RANGE_TYPE t, UINT n, UINT reg, UINT space, UINT off) {
        r[i].RangeType = t;
        r[i].NumDescriptors = n;
        r[i].BaseShaderRegister = reg;
        r[i].RegisterSpace = space;
        r[i].OffsetInDescriptorsFromTableStart = off;
    };
    set(0, D3D12_DESCRIPTOR_RANGE_TYPE_UAV, 3, 0, 0, HeapOutput);
    set(1, D3D12_DESCRIPTOR_RANGE_TYPE_SRV, 1, 1, 0, HeapDepth);
    set(2, D3D12_DESCRIPTOR_RANGE_TYPE_SRV, MaxAlphaTextures, 0, 1, HeapTextures);
    set(3, D3D12_DESCRIPTOR_RANGE_TYPE_SRV, MaxMeshSlots, 0, 2, HeapMeshIndices);
    set(4, D3D12_DESCRIPTOR_RANGE_TYPE_SRV, MaxMeshSlots, 0, 3, HeapMeshUVs);
    set(5, D3D12_DESCRIPTOR_RANGE_TYPE_UAV, 24, 4, 0, HeapAORaw);
    set(6, D3D12_DESCRIPTOR_RANGE_TYPE_SRV, MaxAlphaTextures, 0, 4, HeapTextures);
    set(7, D3D12_DESCRIPTOR_RANGE_TYPE_SRV, MaxMeshSlots, 0, 6, HeapMeshUV1s);
    set(8, D3D12_DESCRIPTOR_RANGE_TYPE_SRV, MaxMeshSlots, 0, 7, HeapMeshPositions);
    set(9, D3D12_DESCRIPTOR_RANGE_TYPE_SRV, 2, 0, 8, HeapProbeViews);
    set(10, D3D12_DESCRIPTOR_RANGE_TYPE_UAV, 3, 0, 9, HeapManyLight);
    set(11, D3D12_DESCRIPTOR_RANGE_TYPE_UAV, 1, 0, 10, HeapMotion); // 0.10.42
    set(12, D3D12_DESCRIPTOR_RANGE_TYPE_SRV, MaxMeshSlots, 0, 10, HeapMeshPrevPositions);
    set(13, D3D12_DESCRIPTOR_RANGE_TYPE_UAV, 1, 2, 10, HeapSurfaceNormals); // 0.10.43: u2 space10
    set(14, D3D12_DESCRIPTOR_RANGE_TYPE_UAV, 1, 1, 10, HeapSkinTrans); // stage 2 (the skin line): u1 space10
    D3D12_ROOT_PARAMETER p[10] = {};
    p[0].ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE;
    p[0].DescriptorTable.NumDescriptorRanges = 15;
    p[0].DescriptorTable.pDescriptorRanges = r;
    auto root = [&](int i, D3D12_ROOT_PARAMETER_TYPE t, UINT reg) {
        p[i].ParameterType = t;
        p[i].Descriptor.ShaderRegister = reg;
    };
    root(1, D3D12_ROOT_PARAMETER_TYPE_SRV, 0);
    root(2, D3D12_ROOT_PARAMETER_TYPE_CBV, 0);
    root(3, D3D12_ROOT_PARAMETER_TYPE_UAV, 3);
    root(4, D3D12_ROOT_PARAMETER_TYPE_SRV, 2);
    root(5, D3D12_ROOT_PARAMETER_TYPE_UAV, 28);
    root(6, D3D12_ROOT_PARAMETER_TYPE_UAV, 29);
    root(7, D3D12_ROOT_PARAMETER_TYPE_UAV, 30);
    root(8, D3D12_ROOT_PARAMETER_TYPE_SRV, 3);
    root(9, D3D12_ROOT_PARAMETER_TYPE_UAV, 31);
    for (auto& q : p)
        q.ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
    D3D12_STATIC_SAMPLER_DESC s = {};
    s.Filter = D3D12_FILTER_MIN_MAG_MIP_LINEAR;
    s.AddressU = s.AddressV = s.AddressW = D3D12_TEXTURE_ADDRESS_MODE_WRAP;
    s.MaxLOD = D3D12_FLOAT32_MAX;
    s.ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
    D3D12_ROOT_SIGNATURE_DESC d = {};
    d.NumParameters = 10;
    d.pParameters = p;
    d.NumStaticSamplers = 1;
    d.pStaticSamplers = &s;
    ComPtr<ID3DBlob> blob, error;
    if (FAILED(D3D12SerializeRootSignature(&d, D3D_ROOT_SIGNATURE_VERSION_1, &blob, &error)))
        return nullptr;
    ComPtr<ID3D12RootSignature> rs;
    dev->CreateRootSignature(0, blob->GetBufferPointer(), blob->GetBufferSize(), IID_PPV_ARGS(&rs));
    return rs;
}

int wmain(int argc, wchar_t** argv)
{
    if (argc < 4)
    {
        fwprintf(stderr, L"psotime <dxil> <salt> <group> [...]\n");
        return 2;
    }
    std::ifstream f(argv[1], std::ios::binary);
    std::vector<char> dxil((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
    if (dxil.empty())
        return 2;
    std::wstring salt = argv[2];

    ComPtr<IDXGIFactory6> factory;
    CreateDXGIFactory1(IID_PPV_ARGS(&factory));
    ComPtr<IDXGIAdapter1> adapter;
    factory->EnumAdapterByGpuPreference(0, DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE, IID_PPV_ARGS(&adapter));
    ComPtr<ID3D12Device5> dev;
    if (FAILED(D3D12CreateDevice(adapter.Get(), D3D_FEATURE_LEVEL_12_0, IID_PPV_ARGS(&dev))))
        return 3;
    ComPtr<ID3D12RootSignature> rs = MakeRootSignature(dev.Get());
    if (!rs)
        return 4;

    for (int g = 3; g < argc; g++)
    {
        std::vector<std::wstring> want;
        std::wstring group = argv[g];
        if (group == L"par")
        {
            // every ray generation shader its own collection, compiled on its own thread; then the pipeline linked from them
            auto t0 = std::chrono::steady_clock::now();
            const int n = static_cast<int>(std::size(RayGens)) + 1;
            std::vector<ComPtr<ID3D12StateObject>> parts(n);
            std::vector<HRESULT> results(n, E_FAIL);
            std::vector<double> took(n, 0.0);
            std::vector<std::thread> threads;
            std::wstring tag = salt + L"_" + std::to_wstring(g);
            for (int k = 0; k < n; k++)
                threads.emplace_back([&, k]() {
                    auto s0 = std::chrono::steady_clock::now();
                    std::vector<std::wstring> names, renamedNames;
                    if (k < n - 1)
                        names.push_back(RayGens[k]);
                    else
                        for (auto o : Others)
                            names.push_back(o);
                    for (auto& nm : names)
                        renamedNames.push_back(nm + L"_" + tag);
                    std::vector<D3D12_EXPORT_DESC> ex(names.size());
                    for (size_t i = 0; i < names.size(); i++)
                    {
                        ex[i].Name = renamedNames[i].c_str();
                        ex[i].ExportToRename = names[i].c_str();
                    }
                    D3D12_DXIL_LIBRARY_DESC lib = {};
                    lib.DXILLibrary.pShaderBytecode = dxil.data();
                    lib.DXILLibrary.BytecodeLength = dxil.size();
                    lib.NumExports = static_cast<UINT>(ex.size());
                    lib.pExports = ex.data();
                    std::wstring hg = L"HitGroup_" + tag, bg = L"BadgeHitGroup_" + tag;
                    std::wstring ch = L"ClosestHit_" + tag, ah = L"SceneAnyHit_" + tag, bh = L"BadgeHit_" + tag;
                    D3D12_HIT_GROUP_DESC hit = {}, badge = {};
                    hit.HitGroupExport = hg.c_str();
                    hit.Type = D3D12_HIT_GROUP_TYPE_TRIANGLES;
                    hit.ClosestHitShaderImport = ch.c_str();
                    hit.AnyHitShaderImport = ah.c_str();
                    badge.HitGroupExport = bg.c_str();
                    badge.Type = D3D12_HIT_GROUP_TYPE_TRIANGLES;
                    badge.ClosestHitShaderImport = bh.c_str();
                    D3D12_RAYTRACING_SHADER_CONFIG shader = {7 * sizeof(float), 2 * sizeof(float)};
                    D3D12_GLOBAL_ROOT_SIGNATURE global = {rs.Get()};
                    D3D12_RAYTRACING_PIPELINE_CONFIG pipe = {1};
                    std::vector<D3D12_STATE_SUBOBJECT> sub = {{D3D12_STATE_SUBOBJECT_TYPE_DXIL_LIBRARY, &lib},
                                                              {D3D12_STATE_SUBOBJECT_TYPE_RAYTRACING_SHADER_CONFIG, &shader},
                                                              {D3D12_STATE_SUBOBJECT_TYPE_GLOBAL_ROOT_SIGNATURE, &global},
                                                              {D3D12_STATE_SUBOBJECT_TYPE_RAYTRACING_PIPELINE_CONFIG, &pipe}};
                    if (k == n - 1)
                    {
                        sub.push_back({D3D12_STATE_SUBOBJECT_TYPE_HIT_GROUP, &hit});
                        sub.push_back({D3D12_STATE_SUBOBJECT_TYPE_HIT_GROUP, &badge});
                    }
                    D3D12_STATE_OBJECT_DESC d = {D3D12_STATE_OBJECT_TYPE_COLLECTION, static_cast<UINT>(sub.size()), sub.data()};
                    results[k] = dev->CreateStateObject(&d, IID_PPV_ARGS(&parts[k]));
                    took[k] = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - s0).count();
                });
            for (auto& t : threads)
                t.join();
            double compiled = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
            std::vector<D3D12_EXISTING_COLLECTION_DESC> existing(n);
            std::vector<D3D12_STATE_SUBOBJECT> sub;
            bool ok = true;
            for (int k = 0; k < n; k++)
            {
                ok = ok && SUCCEEDED(results[k]);
                existing[k].pExistingCollection = parts[k].Get();
                sub.push_back({D3D12_STATE_SUBOBJECT_TYPE_EXISTING_COLLECTION, &existing[k]});
            }
            D3D12_RAYTRACING_SHADER_CONFIG shader = {7 * sizeof(float), 2 * sizeof(float)};
            D3D12_GLOBAL_ROOT_SIGNATURE global = {rs.Get()};
            D3D12_RAYTRACING_PIPELINE_CONFIG pipe = {1};
            sub.push_back({D3D12_STATE_SUBOBJECT_TYPE_RAYTRACING_SHADER_CONFIG, &shader});
            sub.push_back({D3D12_STATE_SUBOBJECT_TYPE_GLOBAL_ROOT_SIGNATURE, &global});
            sub.push_back({D3D12_STATE_SUBOBJECT_TYPE_RAYTRACING_PIPELINE_CONFIG, &pipe});
            D3D12_STATE_OBJECT_DESC d = {D3D12_STATE_OBJECT_TYPE_RAYTRACING_PIPELINE, static_cast<UINT>(sub.size()), sub.data()};
            ComPtr<ID3D12StateObject> so;
            HRESULT hr = ok ? dev->CreateStateObject(&d, IID_PPV_ARGS(&so)) : E_FAIL;
            double total = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
            double longest = 0.0;
            for (double t : took)
                longest = std::max(longest, t);
            wprintf(L"%8.0f ms  par (collections %0.f ms, longest %0.f ms, link %0.f ms)%s\n", total, compiled, longest, total - compiled,
                    SUCCEEDED(hr) ? L"" : L"  FAILED");
            fflush(stdout);
            continue;
        }
        if (group == L"all")
            for (auto n : RayGens)
                want.push_back(n);
        else if (group != L"none")
            for (size_t a = 0, b; a <= group.size(); a = b + 1)
            {
                b = group.find(L'+', a);
                if (b == std::wstring::npos)
                    b = group.size();
                want.push_back(group.substr(a, b - a));
            }
        for (auto n : Others)
            want.push_back(n);
        std::vector<std::wstring> renamed;
        for (auto& n : want)
            renamed.push_back(n + L"_" + salt + L"_" + std::to_wstring(g));
        std::vector<D3D12_EXPORT_DESC> exports(want.size());
        for (size_t i = 0; i < want.size(); i++)
        {
            exports[i].Name = renamed[i].c_str();
            exports[i].ExportToRename = want[i].c_str();
        }
        auto nameOf = [&](const wchar_t* n) {
            for (size_t i = 0; i < want.size(); i++)
                if (want[i] == n)
                    return renamed[i].c_str();
            return n;
        };
        D3D12_DXIL_LIBRARY_DESC library = {};
        library.DXILLibrary.pShaderBytecode = dxil.data();
        library.DXILLibrary.BytecodeLength = dxil.size();
        library.NumExports = static_cast<UINT>(exports.size());
        library.pExports = exports.data();
        std::wstring hgName = L"HitGroup_" + salt + L"_" + std::to_wstring(g), bgName = L"BadgeHitGroup_" + salt + L"_" + std::to_wstring(g);
        D3D12_HIT_GROUP_DESC hit = {}, badge = {};
        hit.HitGroupExport = hgName.c_str();
        hit.Type = D3D12_HIT_GROUP_TYPE_TRIANGLES;
        hit.ClosestHitShaderImport = nameOf(L"ClosestHit");
        hit.AnyHitShaderImport = nameOf(L"SceneAnyHit");
        badge.HitGroupExport = bgName.c_str();
        badge.Type = D3D12_HIT_GROUP_TYPE_TRIANGLES;
        badge.ClosestHitShaderImport = nameOf(L"BadgeHit");
        D3D12_RAYTRACING_SHADER_CONFIG shader = {7 * sizeof(float), 2 * sizeof(float)};
        D3D12_GLOBAL_ROOT_SIGNATURE global = {rs.Get()};
        D3D12_RAYTRACING_PIPELINE_CONFIG pipe = {1};
        D3D12_STATE_SUBOBJECT sub[6] = {{D3D12_STATE_SUBOBJECT_TYPE_DXIL_LIBRARY, &library},
                                        {D3D12_STATE_SUBOBJECT_TYPE_HIT_GROUP, &hit},
                                        {D3D12_STATE_SUBOBJECT_TYPE_HIT_GROUP, &badge},
                                        {D3D12_STATE_SUBOBJECT_TYPE_RAYTRACING_SHADER_CONFIG, &shader},
                                        {D3D12_STATE_SUBOBJECT_TYPE_GLOBAL_ROOT_SIGNATURE, &global},
                                        {D3D12_STATE_SUBOBJECT_TYPE_RAYTRACING_PIPELINE_CONFIG, &pipe}};
        D3D12_STATE_OBJECT_DESC desc = {D3D12_STATE_OBJECT_TYPE_RAYTRACING_PIPELINE, 6, sub};
        ComPtr<ID3D12StateObject> so;
        auto t0 = std::chrono::steady_clock::now();
        HRESULT hr = dev->CreateStateObject(&desc, IID_PPV_ARGS(&so));
        double ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
        wprintf(L"%8.0f ms  %s%s\n", ms, group.c_str(), SUCCEEDED(hr) ? L"" : L"  FAILED");
        fflush(stdout);
    }
    return 0;
}
