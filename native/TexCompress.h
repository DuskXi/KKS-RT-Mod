// 2026-11-12 (VRAM for 12 / 16 GB cards; docs/显存与性能方案.md section 8): textures compressed to BC7 on the game's
// own D3D11 device. Material Editor 3.9 decodes every texture of a card into an uncompressed ARGB32 render texture with mips
// (4096 x 4096: 85 MB); seventeen characters held 7 GB of them. BC7 is a quarter of that, the format the game's own assets
// would use. Included in RTBridge.cpp's anonymous namespace (Log, CHECK); independent of the ray tracing: works with it off.
//
//   RTB_TexCompressBegin (main thread, inside the hook that made the texture): checks the source, creates the BC7 target and
//     its shader view (the D3D11 device is free-threaded) and hands back the view for Texture2D.CreateExternalTexture. The
//     source's pixels may not exist yet: Unity's render thread draws them later.
//   EventCompress (render thread, CommandBuffer.IssuePluginEventAndData right after, so after the draw that fills the source):
//     per mip one dispatch of Bc7.hlsl into a block texture, then CopySubresourceRegion into the BC7 mip; Unity's context
//     state swapped out and back as the composite does. The source is let go then.
//   EventRelease (render thread, when the managed side sees Unity's wrapper destroyed): the target released. Unity's commands
//     that still use it were queued before this event.

namespace TexCompress
{
    constexpr int EventCompress = 300;
    constexpr int EventRelease = 301;

    struct Job
    {
        ComPtr<ID3D11Texture2D> source; // until encoded
        DXGI_FORMAT readFormat = DXGI_FORMAT_UNKNOWN;
        ComPtr<ID3D11Texture2D> target; // BC7_TYPELESS: the bridge's own copies read it as sRGB colour, as they did the source
        ComPtr<ID3D11ShaderResourceView> view;
        UINT width = 0, height = 0, mips = 0;
        UINT candidates = 2;
        UINT64 bytes = 0, sourceBytes = 0;
        bool encoded = false;
        bool srgb = false; // the source holds sRGB-encoded colour (Unity samples it through an sRGB view)
    };

    std::mutex g_mutex;
    std::unordered_map<int, Job> g_jobs;
    int g_nextId = 1;
    bool g_initTried = false, g_initOk = false;
    ComPtr<ID3D11Device> g_device;
    ComPtr<ID3D11DeviceContext1> g_context;
    ComPtr<ID3DDeviceContextState> g_state;
    ComPtr<ID3D11ComputeShader> g_shader;
    ComPtr<ID3D11Buffer> g_params;
    ComPtr<ID3D11Texture2D> g_blocks;
    ComPtr<ID3D11UnorderedAccessView> g_blocksUav;
    UINT g_blocksWidth = 0, g_blocksHeight = 0;
    std::atomic<int> g_encoded{0}, g_failed{0}, g_released{0};
    std::atomic<long long> g_liveBytes{0}, g_liveSourceBytes{0};

    struct Params
    {
        UINT mipWidth, mipHeight, blocksX, blocksY, mip, candidates, unused0, unused1;
    };

    bool Init(ID3D11Device* device)
    {
        g_device = device;
        ComPtr<ID3D11Device1> device1;
        CHECK(g_device.As(&device1));
        const D3D_FEATURE_LEVEL level = g_device->GetFeatureLevel();
        if (level < D3D_FEATURE_LEVEL_11_0)
        {
            Log("texture compression: feature level 0x%X has no cs_5_0", static_cast<unsigned>(level));
            return false;
        }
        CHECK(device1->CreateDeviceContextState(0, &level, 1, D3D11_SDK_VERSION, __uuidof(ID3D11Device1), nullptr, &g_state));
        ComPtr<ID3D11DeviceContext> context;
        g_device->GetImmediateContext(&context);
        CHECK(context.As(&g_context));
        CHECK(g_device->CreateComputeShader(g_Bc7CS, sizeof(g_Bc7CS), nullptr, &g_shader));
        D3D11_BUFFER_DESC params = {};
        params.ByteWidth = sizeof(Params);
        params.Usage = D3D11_USAGE_DEFAULT;
        params.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        CHECK(g_device->CreateBuffer(&params, nullptr, &g_params));
        return true;
    }

    DXGI_FORMAT ReadFormat(DXGI_FORMAT format)
    {
        switch (format)
        {
        case DXGI_FORMAT_R8G8B8A8_TYPELESS:
        case DXGI_FORMAT_R8G8B8A8_UNORM:
            return DXGI_FORMAT_R8G8B8A8_UNORM;
        case DXGI_FORMAT_B8G8R8A8_TYPELESS:
        case DXGI_FORMAT_B8G8R8A8_UNORM:
            return DXGI_FORMAT_B8G8R8A8_UNORM;
        default:
            return DXGI_FORMAT_UNKNOWN; // a typed sRGB resource cannot be read raw; other formats are not colour textures
        }
    }

    UINT64 Bc7Bytes(UINT width, UINT height, UINT mips)
    {
        UINT64 bytes = 0;
        for (UINT m = 0; m < mips; m++)
        {
            const UINT w = std::max(1u, width >> m), h = std::max(1u, height >> m);
            bytes += static_cast<UINT64>((w + 3) / 4) * ((h + 3) / 4) * 16;
        }
        return bytes;
    }

    // the view for Unity (null: leave the texture as it is); *id the job for EventCompress / EventRelease
    void* Begin(void* sourcePtr, bool srgb, int candidates, int* id)
    {
        if (id)
            *id = 0;
        if (!sourcePtr || !id)
            return nullptr;
        ID3D11Resource* resource = static_cast<ID3D11Resource*>(sourcePtr);
        ComPtr<ID3D11Texture2D> source;
        if (FAILED(resource->QueryInterface(IID_PPV_ARGS(&source))))
            return nullptr;
        D3D11_TEXTURE2D_DESC desc = {};
        source->GetDesc(&desc);
        const DXGI_FORMAT read = ReadFormat(desc.Format);
        if (read == DXGI_FORMAT_UNKNOWN || desc.ArraySize != 1 || desc.SampleDesc.Count != 1 || (desc.BindFlags & D3D11_BIND_SHADER_RESOURCE) == 0 ||
            desc.Width < 4 || desc.Height < 4 || desc.Width % 4 != 0 || desc.Height % 4 != 0 || desc.MipLevels < 1)
            return nullptr;
        ComPtr<ID3D11Device> device;
        source->GetDevice(&device);
        std::lock_guard<std::mutex> lock(g_mutex);
        if (!g_initTried)
        {
            g_initTried = true;
            g_initOk = Init(device.Get());
            Log(g_initOk ? "texture compression: BC7 encoder ready on the game's device" : "texture compression: unavailable (see above)");
        }
        if (!g_initOk || device.Get() != g_device.Get())
            return nullptr;
        Job job;
        job.source = source;
        job.readFormat = read;
        job.width = desc.Width;
        job.height = desc.Height;
        job.mips = desc.MipLevels;
        job.candidates = static_cast<UINT>(std::min(std::max(candidates, 1), 4));
        job.srgb = srgb;
        D3D11_TEXTURE2D_DESC target = {};
        target.Width = desc.Width;
        target.Height = desc.Height;
        target.MipLevels = desc.MipLevels;
        target.ArraySize = 1;
        target.Format = DXGI_FORMAT_BC7_TYPELESS;
        target.SampleDesc.Count = 1;
        target.Usage = D3D11_USAGE_DEFAULT;
        target.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        HRESULT hr = g_device->CreateTexture2D(&target, nullptr, &job.target);
        if (FAILED(hr))
        {
            Log("texture compression: CreateTexture2D(BC7 %ux%u, %u mips) failed: 0x%08X", desc.Width, desc.Height, desc.MipLevels, static_cast<unsigned>(hr));
            return nullptr;
        }
        D3D11_SHADER_RESOURCE_VIEW_DESC view = {};
        view.Format = srgb ? DXGI_FORMAT_BC7_UNORM_SRGB : DXGI_FORMAT_BC7_UNORM;
        view.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
        view.Texture2D.MipLevels = static_cast<UINT>(-1);
        hr = g_device->CreateShaderResourceView(job.target.Get(), &view, &job.view);
        if (FAILED(hr))
        {
            Log("texture compression: the BC7 view failed: 0x%08X", static_cast<unsigned>(hr));
            return nullptr;
        }
        job.bytes = Bc7Bytes(desc.Width, desc.Height, desc.MipLevels);
        job.sourceBytes = job.bytes * 4; // RGBA8: four times BC7, mip for mip
        void* result = job.view.Get();
        *id = g_nextId++;
        g_liveBytes += static_cast<long long>(job.bytes);
        g_liveSourceBytes += static_cast<long long>(job.sourceBytes);
        g_jobs.emplace(*id, std::move(job));
        return result;
    }

    bool EnsureBlocks(UINT width, UINT height)
    {
        if (g_blocks && g_blocksWidth >= width && g_blocksHeight >= height)
            return true;
        g_blocksUav.Reset();
        g_blocks.Reset();
        D3D11_TEXTURE2D_DESC desc = {};
        desc.Width = std::max(width, g_blocksWidth);
        desc.Height = std::max(height, g_blocksHeight);
        desc.MipLevels = 1;
        desc.ArraySize = 1;
        desc.Format = DXGI_FORMAT_R32G32B32A32_UINT;
        desc.SampleDesc.Count = 1;
        desc.Usage = D3D11_USAGE_DEFAULT;
        desc.BindFlags = D3D11_BIND_UNORDERED_ACCESS;
        CHECK(g_device->CreateTexture2D(&desc, nullptr, &g_blocks));
        CHECK(g_device->CreateUnorderedAccessView(g_blocks.Get(), nullptr, &g_blocksUav));
        g_blocksWidth = desc.Width;
        g_blocksHeight = desc.Height;
        return true;
    }

    // the source's own family, typeless: the mip chain's copy of mip 0 is made in it (CopySubresourceRegion within a family)
    DXGI_FORMAT Family(DXGI_FORMAT read)
    {
        return read == DXGI_FORMAT_B8G8R8A8_UNORM ? DXGI_FORMAT_B8G8R8A8_TYPELESS : DXGI_FORMAT_R8G8B8A8_TYPELESS;
    }

    bool Encode(Job& job)
    {
        // 2026-11-13 (the first check in the game: hair gone, eye make-up red - the lower mips were empty): Unity makes a
        // render texture's mips when it next needs them, after this event. The encoder reads a mip chain of its own instead:
        // mip 0 copied from the source, the rest made by the GPU (GenerateMips, as Unity's own would be), for this job only
        D3D11_TEXTURE2D_DESC chainDesc = {};
        chainDesc.Width = job.width;
        chainDesc.Height = job.height;
        chainDesc.MipLevels = job.mips;
        chainDesc.ArraySize = 1;
        chainDesc.Format = Family(job.readFormat);
        chainDesc.SampleDesc.Count = 1;
        chainDesc.Usage = D3D11_USAGE_DEFAULT;
        chainDesc.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
        chainDesc.MiscFlags = job.mips > 1 ? D3D11_RESOURCE_MISC_GENERATE_MIPS : 0;
        ComPtr<ID3D11Texture2D> chain;
        CHECK(g_device->CreateTexture2D(&chainDesc, nullptr, &chain));
        D3D11_SHADER_RESOURCE_VIEW_DESC read = {};
        read.Format = job.readFormat;
        read.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
        read.Texture2D.MipLevels = job.mips;
        ComPtr<ID3D11ShaderResourceView> sourceView;
        CHECK(g_device->CreateShaderResourceView(chain.Get(), &read, &sourceView));
        // 2026-11-13 (the second check in the game: hair 26 % and the whites of the eyes 20 % darker at a distance): the mips
        // averaged as Unity averages them - an sRGB texture's in linear light, through an sRGB view (averaging the encoded values
        // darkens thin bright strands on a dark ground); the encoder still reads the stored values
        ComPtr<ID3D11ShaderResourceView> mipView = sourceView;
        if (job.srgb && job.mips > 1)
        {
            D3D11_SHADER_RESOURCE_VIEW_DESC linear = read;
            linear.Format = job.readFormat == DXGI_FORMAT_B8G8R8A8_UNORM ? DXGI_FORMAT_B8G8R8A8_UNORM_SRGB : DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
            CHECK(g_device->CreateShaderResourceView(chain.Get(), &linear, mipView.ReleaseAndGetAddressOf()));
        }
        if (!EnsureBlocks((job.width + 3) / 4, (job.height + 3) / 4))
            return false;
        ComPtr<ID3DDeviceContextState> unityState;
        g_context->SwapDeviceContextState(g_state.Get(), &unityState);
        g_context->CopySubresourceRegion(chain.Get(), 0, 0, 0, 0, job.source.Get(), 0, nullptr);
        if (job.mips > 1)
            g_context->GenerateMips(mipView.Get());
        g_context->CSSetShader(g_shader.Get(), nullptr, 0);
        ID3D11Buffer* buffers[] = {g_params.Get()};
        g_context->CSSetConstantBuffers(0, 1, buffers);
        ID3D11ShaderResourceView* views[] = {sourceView.Get()};
        g_context->CSSetShaderResources(0, 1, views);
        for (UINT m = 0; m < job.mips; m++)
        {
            Params p = {};
            p.mipWidth = std::max(1u, job.width >> m);
            p.mipHeight = std::max(1u, job.height >> m);
            p.blocksX = (p.mipWidth + 3) / 4;
            p.blocksY = (p.mipHeight + 3) / 4;
            p.mip = m;
            p.candidates = job.candidates;
            g_context->UpdateSubresource(g_params.Get(), 0, nullptr, &p, 0, 0);
            ID3D11UnorderedAccessView* uavs[] = {g_blocksUav.Get()};
            g_context->CSSetUnorderedAccessViews(0, 1, uavs, nullptr);
            g_context->Dispatch((p.blocksX + 7) / 8, (p.blocksY + 3) / 4, 1);
            ID3D11UnorderedAccessView* noUavs[] = {nullptr};
            g_context->CSSetUnorderedAccessViews(0, 1, noUavs, nullptr);
            // one block texel per 4 x 4 texels of the BC7 mip (a mip under 4 x 4 still takes one whole block)
            D3D11_BOX box = {0, 0, 0, p.blocksX, p.blocksY, 1};
            g_context->CopySubresourceRegion(job.target.Get(), D3D11CalcSubresource(m, 0, job.mips), 0, 0, 0, g_blocks.Get(), 0, &box);
        }
        ID3D11ShaderResourceView* noViews[] = {nullptr};
        g_context->CSSetShaderResources(0, 1, noViews);
        g_context->SwapDeviceContextState(unityState.Get(), nullptr);
        return true;
    }

    void Run(int id)
    {
        std::lock_guard<std::mutex> lock(g_mutex);
        auto it = g_jobs.find(id);
        if (it == g_jobs.end() || it->second.encoded || !g_initOk)
            return;
        Job& job = it->second;
        if (Encode(job))
            g_encoded++;
        else
        {
            g_failed++;
            Log("texture compression: job %d (%ux%u) failed: its texture stays black", id, job.width, job.height);
        }
        job.encoded = true;
        job.source.Reset();
    }

    void Release(int id)
    {
        std::lock_guard<std::mutex> lock(g_mutex);
        auto it = g_jobs.find(id);
        if (it == g_jobs.end())
            return;
        g_liveBytes -= static_cast<long long>(it->second.bytes);
        g_liveSourceBytes -= static_cast<long long>(it->second.sourceBytes);
        g_jobs.erase(it);
        g_released++;
    }

    // no C++ objects here: structured exception handling (a fault ends the compression, not the game)
    int EventGuarded(int eventId, int id)
    {
        __try
        {
            if (eventId == EventCompress)
                Run(id);
            else
                Release(id);
            return 0;
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            return static_cast<int>(GetExceptionCode());
        }
    }

    void Event(int eventId, int id)
    {
        const int code = EventGuarded(eventId, id);
        if (code != 0)
        {
            g_initOk = false;
            Log("texture compression: exception 0x%08X in event %d: compression off for this session", static_cast<unsigned>(code), eventId);
        }
    }
}
