// KKS RT Bridge, HDR output (docs/hdr/方案.md, section 3): the output layer. A child window over the game's, taking no input
// (WS_DISABLED: the mouse and the keys go to the game's own), with an HDR10 swap chain on Unity's D3D11 device. At a frame's end
// Unity's finished picture, its interface in it, is copied, encoded (HdrLayer.hlsl) and presented there; Unity's own window and
// swap chain go on beneath it untouched. Off, there is no window, no event and no drawing.
//
// Apart from the ray tracing: a state of its own, so a fault here only ends the layer (Failed, the picture is Unity's again).
//
// Threads: the main thread (Unity's window thread) makes the window and the swap chain and destroys the window; the render
// thread draws and presents. The swap chain is never resized: ResizeBuffers on the render thread may send messages to the
// window's thread while that one waits for the render thread. A new size is a new layer: the main thread asks the old one to
// retire, the render thread lets go of it, the main thread destroys its window.
#pragma once


#include <dxgi1_6.h>

#include "gen/HdrLayerPS.h"  // g_HdrLayerPS, g_HdrTurnedPS, built from HdrLayer.hlsl
#include "gen/HdrTurnedPS.h"
#include "gen/HdrRegionPS.h" // g_HdrRegionPS

#pragma comment(lib, "user32.lib")

namespace HdrLayer
{
    constexpr int EventBeforeUi = 210; // the camera's AfterEverything: the picture before the interface
    constexpr int EventPresent = 211;  // the end of the frame: encode and present

    enum State
    {
        LayerOff = 0,
        LayerReady = 1,
        LayerRetiring = 2, // asked by the main thread; the render thread lets go at its next event
        LayerRetired = 3,  // only the window is left
        LayerFailed = 4,
    };

    struct Params
    {
        float white, peak;
        uint32_t mode, flags;
        float width, height, contrast, depth, wide, pad[3];
    };

    struct RegionPass // HdrLayer.hlsl, RegionPS
    {
        int32_t step, radius, width, height;
    };

    struct Copy // Unity's target copied into a texture we may read
    {
        ComPtr<ID3D11Texture2D> texture;
        ComPtr<ID3D11ShaderResourceView> view;
        DXGI_FORMAT from = DXGI_FORMAT_UNKNOWN;
    };

    struct Timer
    {
        ComPtr<ID3D11Query> disjoint, begin, end;
        bool pending = false;
    };

    struct Layer
    {
        HWND window = nullptr;
        UINT width = 0, height = 0;
        ComPtr<ID3D11Device> device;
        ComPtr<ID3D11DeviceContext> context;
        ComPtr<ID3D11DeviceContext1> context1;
        ComPtr<IDXGISwapChain4> swap;
        ComPtr<ID3DDeviceContextState> state;
        ComPtr<ID3D11VertexShader> vs;
        ComPtr<ID3D11PixelShader> ps;
        ComPtr<ID3D11Buffer> constants;
        ComPtr<ID3D11RasterizerState> raster;
        ComPtr<ID3D11DepthStencilState> noDepth;
        Copy finished, beforeUi;
        ComPtr<ID3D11SamplerState> smooth;
        // the HDR picture and the SDR one after its curve (Unity's textures, set by RTB_HdrSources)
        ComPtr<ID3D11Resource> mapped, afterCurve, afterEffects;
        ComPtr<ID3D11ShaderResourceView> mappedView, afterCurveView, afterEffectsView;
        bool sourcesFit = false; // the HDR picture is there at the layer's size
        bool inner = false;      // it is of another size: super resolution's inner one, shown as Upscale.h upscaled it
        // which way their rows run: asked of the GPU every so often, read back some frames later
        ComPtr<ID3D11PixelShader> turnedPs;
        ComPtr<ID3D11Texture2D> turnedTarget, turnedRead;
        ComPtr<ID3D11RenderTargetView> turnedView;
        int turnedIn = 0; // > 0 frames until it is read; <= 0 until it is asked again
        bool turned = true;
        // the light's large-scale part, for the contrast in the shade (an eighth of the size, two textures in turn)
        ComPtr<ID3D11PixelShader> regionPs;
        ComPtr<ID3D11Buffer> regionPass;
        ComPtr<ID3D11RenderTargetView> regionTarget[2];
        ComPtr<ID3D11ShaderResourceView> regionView[2];
        UINT regionWidth = 0, regionHeight = 0;
        bool beforeUiFresh = false, shown = false;
        Timer timers[6];
        int timer = 0;
    };

    std::atomic<int> g_layerState{LayerOff};
    // (made once and never destroyed: at the process's end the D3D DLLs may be gone before this one's destructors run)
    Layer& g_layer = *new Layer; // the main thread's while Off / Retired / Failed, the render thread's while Ready / Retiring
    HWND g_window = nullptr; // the main thread's
    std::atomic<float> g_white{203.0f}, g_peak{1000.0f}, g_contrast{1.0f}, g_depth{3.0f}, g_wide{0.0f};
    std::atomic<int> g_byRegion{0};
    std::atomic<int> g_mode{0}, g_rowsUp{0};
    std::mutex g_mutex; // the two below
    std::wstring g_dumpPath;
    std::string g_why;
    ComPtr<ID3D11Resource>&g_mapped = *new ComPtr<ID3D11Resource>, &g_afterCurve = *new ComPtr<ID3D11Resource>, &g_afterEffects = *new ComPtr<ID3D11Resource>; // (with g_mutex) handed over by the main thread
    std::atomic<uint32_t> g_sources{0}; // counts the hand-overs
    // figures since they were last read: presents, the render thread's ms in our event, the GPU's ms
    std::atomic<int> g_presents{0}, g_gpuFrames{0};
    std::atomic<double> g_cpuSum{0.0}, g_cpuMax{0.0}, g_presentSum{0.0}, g_gpuSum{0.0};

    double Ms()
    {
        static const double perMs = [] { LARGE_INTEGER f; QueryPerformanceFrequency(&f); return f.QuadPart / 1000.0; }();
        LARGE_INTEGER t;
        QueryPerformanceCounter(&t);
        return static_cast<double>(t.QuadPart) / perMs;
    }

    void Add(std::atomic<double>& sum, double value)
    {
        sum.store(sum.load() + value); // one writer (the render thread); a reader's reset in between loses a frame at most
    }

    void Fail(const char* what, HRESULT hr)
    {
        char text[160];
        snprintf(text, sizeof(text), "%s (0x%08X)", what, static_cast<unsigned>(hr));
        {
            std::lock_guard<std::mutex> lock(g_mutex);
            g_why = text;
        }
        Log("HDR output: %s: the layer is off, the picture is the game's own", text);
    }

#define HDR_CHECK(x)                            \
    do                                          \
    {                                           \
        const HRESULT hdrHr = (x);              \
        if (FAILED(hdrHr))                      \
        {                                       \
            Fail(#x, hdrHr);                    \
            return false;                       \
        }                                       \
    } while (0)

    LRESULT CALLBACK WindowProc(HWND window, UINT message, WPARAM w, LPARAM l)
    {
        if (message == WM_ERASEBKGND)
            return 1;
        if (message == WM_NCHITTEST)
            return HTTRANSPARENT;
        return DefWindowProcW(window, message, w, l);
    }

    // the main thread
    bool Open(Layer& a, ID3D11Device* device, HWND parent, int x, int y, int cx, int cy, UINT width, UINT height)
    {
        static ATOM windowClass = 0;
        if (!windowClass)
        {
            WNDCLASSW c = {};
            c.lpfnWndProc = WindowProc;
            c.hInstance = GetModuleHandleW(nullptr);
            c.lpszClassName = L"KKS RT Bridge HDR output";
            windowClass = RegisterClassW(&c);
        }
        a.width = width;
        a.height = height;
        a.device = device;
        device->GetImmediateContext(&a.context);
        HDR_CHECK(a.context.As(&a.context1));
        // not shown until the first picture is in it
        g_window = a.window = CreateWindowExW(WS_EX_NOPARENTNOTIFY, L"KKS RT Bridge HDR output", L"", WS_CHILD | WS_DISABLED, x, y, cx, cy, parent, nullptr,
                                              GetModuleHandleW(nullptr), nullptr);
        if (!a.window)
        {
            Fail("no window", HRESULT_FROM_WIN32(GetLastError()));
            return false;
        }
        ComPtr<IDXGIDevice> dxgi;
        HDR_CHECK(a.device.As(&dxgi));
        ComPtr<IDXGIAdapter> adapter;
        HDR_CHECK(dxgi->GetAdapter(&adapter));
        ComPtr<IDXGIFactory2> factory;
        HDR_CHECK(adapter->GetParent(IID_PPV_ARGS(&factory)));
        DXGI_SWAP_CHAIN_DESC1 desc = {};
        desc.Width = width;
        desc.Height = height;
        desc.Format = DXGI_FORMAT_R10G10B10A2_UNORM;
        desc.SampleDesc.Count = 1;
        desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        desc.BufferCount = 2;
        desc.Scaling = DXGI_SCALING_STRETCH;
        desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        ComPtr<IDXGISwapChain1> swap;
        HDR_CHECK(factory->CreateSwapChainForHwnd(device, a.window, &desc, nullptr, nullptr, &swap));
        factory->MakeWindowAssociation(a.window, DXGI_MWA_NO_WINDOW_CHANGES | DXGI_MWA_NO_ALT_ENTER);
        HDR_CHECK(swap.As(&a.swap));
        UINT support = 0;
        HDR_CHECK(a.swap->CheckColorSpaceSupport(DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020, &support));
        if (!(support & DXGI_SWAP_CHAIN_COLOR_SPACE_SUPPORT_FLAG_PRESENT))
        {
            Fail("HDR10 cannot be presented here", E_NOTIMPL);
            return false;
        }
        HDR_CHECK(a.swap->SetColorSpace1(DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020));
        // (no SetHDRMetaData: the picture is mapped for this display already, and a display that follows the metadata would show
        // the peak's calibration and the game by different curves)

        ComPtr<ID3D11Device1> device1;
        HDR_CHECK(a.device.As(&device1));
        const D3D_FEATURE_LEVEL level = device->GetFeatureLevel();
        HDR_CHECK(device1->CreateDeviceContextState(0, &level, 1, D3D11_SDK_VERSION, __uuidof(ID3D11Device1), nullptr, &a.state));
        HDR_CHECK(device->CreateVertexShader(g_CompositeVS, sizeof(g_CompositeVS), nullptr, &a.vs));
        HDR_CHECK(device->CreatePixelShader(g_HdrLayerPS, sizeof(g_HdrLayerPS), nullptr, &a.ps));
        HDR_CHECK(device->CreatePixelShader(g_HdrTurnedPS, sizeof(g_HdrTurnedPS), nullptr, &a.turnedPs));
        HDR_CHECK(device->CreatePixelShader(g_HdrRegionPS, sizeof(g_HdrRegionPS), nullptr, &a.regionPs));
        a.regionWidth = std::max(width / 8, 1u);
        a.regionHeight = std::max(height / 8, 1u);
        for (int i = 0; i < 2; i++)
        {
            const D3D11_TEXTURE2D_DESC r = {a.regionWidth, a.regionHeight, 1, 1, DXGI_FORMAT_R32G32_FLOAT, {1, 0}, D3D11_USAGE_DEFAULT,
                                            D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE, 0, 0};
            ComPtr<ID3D11Texture2D> texture;
            HDR_CHECK(device->CreateTexture2D(&r, nullptr, &texture));
            HDR_CHECK(device->CreateRenderTargetView(texture.Get(), nullptr, &a.regionTarget[i]));
            HDR_CHECK(device->CreateShaderResourceView(texture.Get(), nullptr, &a.regionView[i]));
        }
        const D3D11_BUFFER_DESC pass = {sizeof(RegionPass), D3D11_USAGE_DEFAULT, D3D11_BIND_CONSTANT_BUFFER, 0, 0, 0};
        HDR_CHECK(device->CreateBuffer(&pass, nullptr, &a.regionPass));
        const D3D11_SAMPLER_DESC smooth = {D3D11_FILTER_MIN_MAG_MIP_LINEAR, D3D11_TEXTURE_ADDRESS_CLAMP, D3D11_TEXTURE_ADDRESS_CLAMP, D3D11_TEXTURE_ADDRESS_CLAMP,
                                           0.0f, 1, D3D11_COMPARISON_NEVER, {0.0f, 0.0f, 0.0f, 0.0f}, 0.0f, D3D11_FLOAT32_MAX};
        HDR_CHECK(device->CreateSamplerState(&smooth, &a.smooth));
        D3D11_TEXTURE2D_DESC one = {1, 1, 1, 1, DXGI_FORMAT_R32G32B32A32_FLOAT, {1, 0}, D3D11_USAGE_DEFAULT, D3D11_BIND_RENDER_TARGET, 0, 0};
        HDR_CHECK(device->CreateTexture2D(&one, nullptr, &a.turnedTarget));
        HDR_CHECK(device->CreateRenderTargetView(a.turnedTarget.Get(), nullptr, &a.turnedView));
        one.Usage = D3D11_USAGE_STAGING;
        one.BindFlags = 0;
        one.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        HDR_CHECK(device->CreateTexture2D(&one, nullptr, &a.turnedRead));
        D3D11_BUFFER_DESC buffer = {sizeof(Params), D3D11_USAGE_DEFAULT, D3D11_BIND_CONSTANT_BUFFER, 0, 0, 0};
        HDR_CHECK(device->CreateBuffer(&buffer, nullptr, &a.constants));
        D3D11_RASTERIZER_DESC raster = {};
        raster.FillMode = D3D11_FILL_SOLID;
        raster.CullMode = D3D11_CULL_NONE;
        raster.DepthClipEnable = TRUE;
        HDR_CHECK(device->CreateRasterizerState(&raster, &a.raster));
        D3D11_DEPTH_STENCIL_DESC depth = {};
        HDR_CHECK(device->CreateDepthStencilState(&depth, &a.noDepth));
        for (Timer& t : a.timers)
        {
            D3D11_QUERY_DESC q = {D3D11_QUERY_TIMESTAMP_DISJOINT, 0};
            HDR_CHECK(device->CreateQuery(&q, &t.disjoint));
            q.Query = D3D11_QUERY_TIMESTAMP;
            HDR_CHECK(device->CreateQuery(&q, &t.begin));
            HDR_CHECK(device->CreateQuery(&q, &t.end));
        }
        return true;
    }

    // the render target Unity has bound, copied (its 8-bit formats to a typeless one, read through an sRGB view: linear light)
    bool CopyTarget(Layer& a, Copy& copy, bool mips)
    {
        ComPtr<ID3D11RenderTargetView> target;
        a.context->OMGetRenderTargets(1, &target, nullptr);
        if (!target)
            return false;
        ComPtr<ID3D11Resource> resource;
        target->GetResource(&resource);
        ComPtr<ID3D11Texture2D> texture;
        if (FAILED(resource.As(&texture)))
            return false;
        D3D11_TEXTURE2D_DESC d = {};
        texture->GetDesc(&d);
        if (d.Width != a.width || d.Height != a.height)
            return false;
        DXGI_FORMAT stored = d.Format, read = d.Format;
        const bool rgba = d.Format == DXGI_FORMAT_R8G8B8A8_TYPELESS || d.Format == DXGI_FORMAT_R8G8B8A8_UNORM || d.Format == DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
        const bool bgra = d.Format == DXGI_FORMAT_B8G8R8A8_TYPELESS || d.Format == DXGI_FORMAT_B8G8R8A8_UNORM || d.Format == DXGI_FORMAT_B8G8R8A8_UNORM_SRGB;
        if (rgba)
            stored = DXGI_FORMAT_R8G8B8A8_TYPELESS, read = DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
        if (bgra)
            stored = DXGI_FORMAT_B8G8R8A8_TYPELESS, read = DXGI_FORMAT_B8G8R8A8_UNORM_SRGB;
        if (stored == DXGI_FORMAT_R16G16B16A16_TYPELESS)
            read = DXGI_FORMAT_R16G16B16A16_FLOAT;
        if (!copy.texture || copy.from != d.Format)
        {
            copy = Copy();
            D3D11_TEXTURE2D_DESC own = d;
            own.Format = stored;
            own.ArraySize = 1;
            own.MipLevels = mips ? 4 : 1;
            own.SampleDesc = {1, 0};
            own.Usage = D3D11_USAGE_DEFAULT;
            own.BindFlags = D3D11_BIND_SHADER_RESOURCE | (mips ? D3D11_BIND_RENDER_TARGET : 0u);
            own.CPUAccessFlags = 0;
            own.MiscFlags = mips ? D3D11_RESOURCE_MISC_GENERATE_MIPS : 0u;
            HDR_CHECK(a.device->CreateTexture2D(&own, nullptr, &copy.texture));
            const D3D11_SHADER_RESOURCE_VIEW_DESC view = CD3D11_SHADER_RESOURCE_VIEW_DESC(D3D11_SRV_DIMENSION_TEXTURE2D, read, 0, own.MipLevels);
            HDR_CHECK(a.device->CreateShaderResourceView(copy.texture.Get(), &view, &copy.view));
            copy.from = d.Format;
            Log("HDR output: %s from %p, %ux%u, format %d, %u samples", &copy == &a.finished ? "the finished picture" : "the picture before the interface",
                static_cast<void*>(texture.Get()), d.Width, d.Height, static_cast<int>(d.Format), d.SampleDesc.Count);
        }
        if (d.SampleDesc.Count > 1)
            a.context->ResolveSubresource(copy.texture.Get(), 0, texture.Get(), 0, read);
        else
            a.context->CopySubresourceRegion(copy.texture.Get(), 0, 0, 0, 0, texture.Get(), 0, nullptr);
        if (mips)
            a.context->GenerateMips(copy.view.Get());
        return true;
    }

    // the main thread's textures taken over (a new pair, or none): views of them, if they are of the layer's size
    void TakeSources(Layer& a, uint32_t& seen)
    {
        const uint32_t now = g_sources.load();
        if (now == seen)
            return;
        seen = now;
        {
            std::lock_guard<std::mutex> lock(g_mutex);
            a.mapped = g_mapped;
            a.afterCurve = g_afterCurve;
            a.afterEffects = g_afterEffects;
        }
        a.mappedView.Reset();
        a.afterCurveView.Reset();
        a.afterEffectsView.Reset();
        a.sourcesFit = a.inner = false;
        a.turnedIn = 0;
        ComPtr<ID3D11Texture2D> texture;
        if (!a.mapped || !a.afterCurve || FAILED(a.mapped.As(&texture)))
            return;
        D3D11_TEXTURE2D_DESC d = {};
        texture->GetDesc(&d);
        // (Unity makes its half-float targets typeless: the view has to name the format)
        const D3D11_SHADER_RESOURCE_VIEW_DESC view = CD3D11_SHADER_RESOURCE_VIEW_DESC(D3D11_SRV_DIMENSION_TEXTURE2D, DXGI_FORMAT_R16G16B16A16_FLOAT, 0, 1);
        a.inner = d.Width != a.width || d.Height != a.height;
        if ((!a.inner && FAILED(a.device->CreateShaderResourceView(a.mapped.Get(), &view, &a.mappedView))) ||
            (a.afterEffects && FAILED(a.device->CreateShaderResourceView(a.afterEffects.Get(), &view, &a.afterEffectsView))) ||
            FAILED(a.device->CreateShaderResourceView(a.afterCurve.Get(), &view, &a.afterCurveView)))
        {
            Log("HDR output: the HDR picture (%ux%u, format %d) cannot be read for the layer (%ux%u): the SDR picture is shown", d.Width, d.Height,
                static_cast<int>(d.Format), a.width, a.height);
            a.inner = false;
            return;
        }
        a.sourcesFit = !a.inner;
    }

    // the state is ours (Present), the views are bound
    void AskTurned(Layer& a)
    {
        a.context->OMSetRenderTargets(1, a.turnedView.GetAddressOf(), nullptr);
        const D3D11_VIEWPORT one = {0.0f, 0.0f, 1.0f, 1.0f, 0.0f, 1.0f};
        a.context->RSSetViewports(1, &one);
        a.context->PSSetShader(a.turnedPs.Get(), nullptr, 0);
        a.context->Draw(3, 0);
        a.context->OMSetRenderTargets(0, nullptr, nullptr);
        a.context->CopyResource(a.turnedRead.Get(), a.turnedTarget.Get());
        a.turnedIn = 8;
    }

    void ReadTurned(Layer& a)
    {
        D3D11_MAPPED_SUBRESOURCE m = {};
        const HRESULT hr = a.context->Map(a.turnedRead.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &m);
        if (hr == DXGI_ERROR_WAS_STILL_DRAWING)
        {
            a.turnedIn = 2;
            return;
        }
        a.turnedIn = -60;
        if (FAILED(hr))
            return;
        const float straight = static_cast<const float*>(m.pData)[0], over = static_cast<const float*>(m.pData)[1];
        a.context->Unmap(a.turnedRead.Get(), 0);
        // only a clear answer counts (an even picture fits either way)
        const bool answer = over < straight;
        if (std::isfinite(straight) && std::isfinite(over) && std::max(straight, over) > 1.5f * std::min(straight, over) + 0.01f && answer != a.turned)
        {
            a.turned = answer;
            Log("HDR output: the HDR picture's rows run %s (difference %.3f, turned over %.3f)", answer ? "the other way" : "the same way", straight, over);
        }
    }

    // the back buffer written to a file for tools/hdr/check_layer.py (width, height, then the 10:10:10:2 pixels)
    void Dump(Layer& a, ID3D11Texture2D* buffer, const std::wstring& path)
    {
        D3D11_TEXTURE2D_DESC d = {};
        buffer->GetDesc(&d);
        d.Usage = D3D11_USAGE_STAGING;
        d.BindFlags = d.MiscFlags = 0;
        d.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        ComPtr<ID3D11Texture2D> staging;
        if (FAILED(a.device->CreateTexture2D(&d, nullptr, &staging)))
            return;
        a.context->CopyResource(staging.Get(), buffer);
        D3D11_MAPPED_SUBRESOURCE m = {};
        if (FAILED(a.context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &m)))
            return;
        FILE* file = nullptr;
        if (_wfopen_s(&file, path.c_str(), L"wb") == 0 && file)
        {
            const UINT size[2] = {d.Width, d.Height};
            fwrite(size, sizeof(UINT), 2, file);
            for (UINT y = 0; y < d.Height; y++)
                fwrite(static_cast<const char*>(m.pData) + static_cast<size_t>(y) * m.RowPitch, 4, d.Width, file);
            fclose(file);
        }
        a.context->Unmap(staging.Get(), 0);
    }

    void ReadTimer(Layer& a, Timer& t)
    {
        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT disjoint = {};
        UINT64 begin = 0, end = 0;
        if (a.context->GetData(t.disjoint.Get(), &disjoint, sizeof(disjoint), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK ||
            a.context->GetData(t.begin.Get(), &begin, sizeof(begin), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK ||
            a.context->GetData(t.end.Get(), &end, sizeof(end), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK)
            return;
        t.pending = false;
        if (!disjoint.Disjoint && disjoint.Frequency && end > begin)
        {
            Add(g_gpuSum, static_cast<double>(end - begin) * 1000.0 / static_cast<double>(disjoint.Frequency));
            g_gpuFrames++;
        }
    }

    // the HDR picture's regions (the state is ours, the views are bound); the last pass ends in regionView[0]
    void DrawRegions(Layer& a)
    {
        const D3D11_VIEWPORT viewport = {0.0f, 0.0f, static_cast<float>(a.regionWidth), static_cast<float>(a.regionHeight), 0.0f, 1.0f};
        a.context->RSSetViewports(1, &viewport);
        a.context->PSSetShader(a.regionPs.Get(), nullptr, 0);
        a.context->PSSetConstantBuffers(1, 1, a.regionPass.GetAddressOf());
        ID3D11ShaderResourceView* none = nullptr;
        for (int step = 0; step < 5; step++)
        {
            const RegionPass pass = {step, static_cast<int32_t>(std::max(a.regionHeight / 12, 2u)), static_cast<int32_t>(a.regionWidth),
                                     static_cast<int32_t>(a.regionHeight)};
            a.context->UpdateSubresource(a.regionPass.Get(), 0, nullptr, &pass, 0, 0);
            a.context->PSSetShaderResources(5, 1, &none);
            a.context->OMSetRenderTargets(1, a.regionTarget[step & 1].GetAddressOf(), nullptr);
            if (step > 0)
                a.context->PSSetShaderResources(5, 1, a.regionView[1 - (step & 1)].GetAddressOf());
            a.context->Draw(3, 0);
        }
        a.context->OMSetRenderTargets(0, nullptr, nullptr);
        a.context->PSSetShaderResources(5, 1, a.regionView[0].GetAddressOf());
    }

    bool Present(Layer& a)
    {
        const double started = Ms();
        Timer& t = a.timers[a.timer];
        if (t.pending)
            ReadTimer(a, t);
        const bool timed = !t.pending;
        if (timed)
        {
            a.context->Begin(t.disjoint.Get());
            a.context->End(t.begin.Get());
        }
        static uint32_t seen = 0;
        if (!a.shown && !a.mappedView)
            seen = g_sources.load() - 1; // a new layer takes them over again
        TakeSources(a, seen);
        if (a.turnedIn > 0 && --a.turnedIn == 0)
            ReadTurned(a);
        else if (a.turnedIn < 0)
            a.turnedIn++;
        const bool copied = CopyTarget(a, a.finished, false);
        if (copied)
        {
            ComPtr<ID3D11Texture2D> buffer;
            HDR_CHECK(a.swap->GetBuffer(0, IID_PPV_ARGS(&buffer)));
            ComPtr<ID3D11RenderTargetView> target;
            HDR_CHECK(a.device->CreateRenderTargetView(buffer.Get(), nullptr, &target));
            const bool before = a.beforeUiFresh && a.beforeUi.view;
            // (with super resolution: this frame's upscaled one, or the SDR picture)
            ID3D11ShaderResourceView* mapped = a.mappedView.Get();
            bool hdrThere = a.sourcesFit;
            if (a.inner && g_upscaler.hdrFresh && g_upscaler.hdrOutputSrv && g_upscaler.textureDisplayWidth == static_cast<int>(a.width) &&
                g_upscaler.textureDisplayHeight == static_cast<int>(a.height))
            {
                mapped = g_upscaler.hdrOutputSrv.Get();
                hdrThere = true;
            }
            g_upscaler.hdrFresh = false;
            const bool regions = hdrThere && before && g_byRegion.load() != 0 && g_contrast.load() > 1.0f;
            const Params params = {g_white.load(), g_peak.load(), static_cast<uint32_t>(g_mode.load()), (g_rowsUp.load() ? 1u : 0u) | (before ? 2u : 0u) |
                                       (before && hdrThere ? 4u : 0u) | (a.turned ? 8u : 0u) | (a.afterEffectsView ? 16u : 0u) | (regions ? 32u : 0u),
                                   static_cast<float>(a.width), static_cast<float>(a.height), g_contrast.load(), g_depth.load(), g_wide.load(), {0.0f, 0.0f, 0.0f}};
            ComPtr<ID3DDeviceContextState> unity;
            a.context1->SwapDeviceContextState(a.state.Get(), &unity);
            a.context->UpdateSubresource(a.constants.Get(), 0, nullptr, &params, 0, 0);
            a.context->RSSetState(a.raster.Get());
            a.context->OMSetDepthStencilState(a.noDepth.Get(), 0);
            a.context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            a.context->VSSetShader(a.vs.Get(), nullptr, 0);
            ID3D11ShaderResourceView* views[5] = {a.finished.view.Get(), before ? a.beforeUi.view.Get() : nullptr, mapped, a.afterCurveView.Get(),
                                                  a.afterEffectsView.Get()};
            a.context->PSSetShaderResources(0, 5, views);
            a.context->PSSetSamplers(0, 1, a.smooth.GetAddressOf());
            a.context->PSSetConstantBuffers(0, 1, a.constants.GetAddressOf());
            if (a.turnedIn == 0 && before && hdrThere)
                AskTurned(a);
            if (regions)
                DrawRegions(a);
            a.context->OMSetRenderTargets(1, target.GetAddressOf(), nullptr);
            const D3D11_VIEWPORT viewport = {0.0f, 0.0f, static_cast<float>(a.width), static_cast<float>(a.height), 0.0f, 1.0f};
            a.context->RSSetViewports(1, &viewport);
            a.context->PSSetShader(a.ps.Get(), nullptr, 0);
            a.context->Draw(3, 0);
            ID3D11ShaderResourceView* none[6] = {};
            a.context->PSSetShaderResources(0, 6, none);
            a.context->OMSetRenderTargets(0, nullptr, nullptr);
            a.context1->SwapDeviceContextState(unity.Get(), nullptr);
            std::wstring dump;
            {
                std::lock_guard<std::mutex> lock(g_mutex);
                dump.swap(g_dumpPath);
            }
            if (!dump.empty())
                Dump(a, buffer.Get(), dump);
        }
        a.beforeUiFresh = false;
        if (timed)
        {
            a.context->End(t.end.Get());
            a.context->End(t.disjoint.Get());
            t.pending = true;
            a.timer = (a.timer + 1) % static_cast<int>(std::size(a.timers));
        }
        if (!copied)
            return true; // another size this frame (the window is changing): the main thread opens a new layer
        // sync interval 0: the game's own present keeps the pace. Never DO_NOT_WAIT: at the display's rate it skipped 397 of
        // 400 frames (tools/hdr/trials/output_layer_cost.cpp)
        const double presenting = Ms();
        const HRESULT hr = a.swap->Present(0, 0);
        const double ended = Ms();
        if (FAILED(hr))
        {
            Fail("Present", hr);
            return false;
        }
        if (!a.shown)
        {
            a.shown = true;
            ShowWindowAsync(a.window, SW_SHOWNOACTIVATE); // (async: never waits for the main thread)
        }
        g_presents++;
        Add(g_presentSum, ended - presenting);
        Add(g_cpuSum, ended - started);
        if (ended - started > g_cpuMax.load())
            g_cpuMax = ended - started;
        return true;
    }

    // everything but the window let go of, on the render thread (the swap chain goes for good once the context has flushed)
    void Release(Layer& a)
    {
        ComPtr<ID3D11DeviceContext> context = a.context;
        a = Layer();
        if (context)
            context->Flush();
    }

    void Handle(int eventId)
    {
        const int state = g_layerState.load();
        if (state == LayerRetiring)
        {
            Release(g_layer);
            g_layerState = LayerRetired;
            return;
        }
        if (state != LayerReady)
            return;
        if (eventId == EventBeforeUi)
            g_layer.beforeUiFresh = CopyTarget(g_layer, g_layer.beforeUi, true);
        else if (eventId == EventPresent && !Present(g_layer))
        {
            ShowWindowAsync(g_layer.window, SW_HIDE);
            Release(g_layer);
            g_layerState = LayerFailed;
        }
    }

    int HandleGuarded(int eventId) // no C++ objects here: SEH
    {
        __try
        {
            Handle(eventId);
            return 0;
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            return static_cast<int>(GetExceptionCode());
        }
    }

    void __stdcall OnEvent(int eventId)
    {
        const int code = HandleGuarded(eventId);
        if (code != 0)
        {
            g_layerState = LayerFailed; // (its objects are left as they are: releasing them might fault again)
            Fail("an exception in the render event", code);
        }
    }

    // what Windows and the display say of the screen the window is on. numbers: 0 HDR on, 1 supported, 2 the display's peak,
    // 3 full frame, 4 least (nits, as it reports them), 5 Windows' SDR white (nits), 6 - 13 its primaries and white (x, y)
    bool Display(HWND window, float* numbers, wchar_t* name, int nameCapacity)
    {
        const HMONITOR monitor = MonitorFromWindow(window, MONITOR_DEFAULTTONEAREST);
        ComPtr<IDXGIFactory1> factory;
        if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory))))
            return false;
        DXGI_OUTPUT_DESC1 desc = {};
        bool found = false;
        ComPtr<IDXGIAdapter1> adapter;
        for (UINT i = 0; !found && factory->EnumAdapters1(i, adapter.ReleaseAndGetAddressOf()) == S_OK; i++)
        {
            ComPtr<IDXGIOutput> output;
            for (UINT j = 0; !found && adapter->EnumOutputs(j, output.ReleaseAndGetAddressOf()) == S_OK; j++)
            {
                ComPtr<IDXGIOutput6> output6;
                found = SUCCEEDED(output.As(&output6)) && SUCCEEDED(output6->GetDesc1(&desc)) && desc.Monitor == monitor;
            }
        }
        if (!found)
            return false;
        numbers[0] = desc.ColorSpace == DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020 ? 1.0f : 0.0f;
        numbers[1] = numbers[0];
        numbers[2] = desc.MaxLuminance;
        numbers[3] = desc.MaxFullFrameLuminance;
        numbers[4] = desc.MinLuminance;
        numbers[5] = 0.0f;
        for (int i = 0; i < 2; i++)
        {
            numbers[6 + i] = desc.RedPrimary[i];
            numbers[8 + i] = desc.GreenPrimary[i];
            numbers[10 + i] = desc.BluePrimary[i];
            numbers[12 + i] = desc.WhitePoint[i];
        }
        if (nameCapacity > 0)
            name[0] = L'\0';
        UINT32 paths = 0, modes = 0;
        if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, &paths, &modes) != ERROR_SUCCESS)
            return true;
        std::vector<DISPLAYCONFIG_PATH_INFO> path(paths);
        std::vector<DISPLAYCONFIG_MODE_INFO> mode(modes);
        if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, &paths, path.data(), &modes, mode.data(), nullptr) != ERROR_SUCCESS)
            return true;
        for (UINT32 i = 0; i < paths; i++)
        {
            DISPLAYCONFIG_SOURCE_DEVICE_NAME source = {};
            source.header = {DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME, sizeof(source), path[i].sourceInfo.adapterId, path[i].sourceInfo.id};
            if (DisplayConfigGetDeviceInfo(&source.header) != ERROR_SUCCESS || wcscmp(source.viewGdiDeviceName, desc.DeviceName) != 0)
                continue;
            DISPLAYCONFIG_TARGET_DEVICE_NAME target = {};
            target.header = {DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME, sizeof(target), path[i].targetInfo.adapterId, path[i].targetInfo.id};
            if (DisplayConfigGetDeviceInfo(&target.header) == ERROR_SUCCESS && nameCapacity > 0)
                wcsncpy_s(name, static_cast<size_t>(nameCapacity), target.monitorFriendlyDeviceName, _TRUNCATE);
            DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO colour = {};
            colour.header = {DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO, sizeof(colour), path[i].targetInfo.adapterId, path[i].targetInfo.id};
            if (DisplayConfigGetDeviceInfo(&colour.header) == ERROR_SUCCESS && colour.advancedColorSupported)
                numbers[1] = 1.0f;
            DISPLAYCONFIG_SDR_WHITE_LEVEL white = {};
            white.header = {DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL, sizeof(white), path[i].targetInfo.adapterId, path[i].targetInfo.id};
            if (DisplayConfigGetDeviceInfo(&white.header) == ERROR_SUCCESS)
                numbers[5] = static_cast<float>(white.SDRWhiteLevel) / 1000.0f * 80.0f;
            break;
        }
        return true;
    }
#undef HDR_CHECK
}

// ---- exports (C# side: managed/Hdr/HdrOutput.cs); the main thread's

RTB_API UnityRenderingEvent RTB_HdrEventFunc()
{
    return HdrLayer::OnEvent;
}

RTB_API int RTB_HdrDisplay(HWND window, float* numbers14, wchar_t* name, int nameCapacity)
{
    return numbers14 && name && HdrLayer::Display(window, numbers14, name, nameCapacity) ? 1 : 0;
}

// texture: any of Unity's (its D3D11 device); x y cx cy: the layer in the parent's client area. 1 made; 0 failed (RTB_HdrWhy) or one is still there
RTB_API int RTB_HdrOpen(ID3D11Resource* texture, HWND parent, int x, int y, int cx, int cy, int width, int height)
{
    using namespace HdrLayer;
    if (g_layerState.load() != LayerOff || g_window || !texture || !IsWindow(parent) || width <= 0 || height <= 0 || cx <= 0 || cy <= 0)
        return 0;
    ComPtr<ID3D11Device> device;
    texture->GetDevice(&device);
    if (!Open(g_layer, device.Get(), parent, x, y, cx, cy, static_cast<UINT>(width), static_cast<UINT>(height)))
    {
        g_layer = Layer(); // (nothing drawn yet: no flush needed)
        if (g_window)
            DestroyWindow(g_window);
        g_window = nullptr;
        g_layerState = LayerFailed;
        return 0;
    }
    g_layerState = LayerReady;
    return 1;
}

// the state (HdrLayer::State); a retired layer's window is destroyed here. close: let go of a running one; again: a failed one
// may be tried again
RTB_API int RTB_HdrTick(int close, int again)
{
    using namespace HdrLayer;
    int ready = LayerReady;
    if (close)
        g_layerState.compare_exchange_strong(ready, LayerRetiring);
    const int state = g_layerState.load();
    if ((state == LayerRetired || state == LayerFailed) && g_window)
    {
        DestroyWindow(g_window);
        g_window = nullptr;
    }
    if (state == LayerRetired || (state == LayerFailed && again))
        g_layerState = LayerOff;
    return g_layerState.load();
}

RTB_API void RTB_HdrParams(float whiteNits, float peakNits, int mode, int rowsUp)
{
    HdrLayer::g_white = std::isfinite(whiteNits) ? std::min(std::max(whiteNits, 10.0f), 1000.0f) : 203.0f;
    HdrLayer::g_peak = std::isfinite(peakNits) ? std::min(std::max(peakNits, 100.0f), 10000.0f) : 1000.0f;
    HdrLayer::g_mode = mode;
    HdrLayer::g_rowsUp = rowsUp;
}

// the HDR picture's contrast about mid grey (1 none), how many stops below it goes on, by region in the shade or plain, and how far
// saturated colours go towards Display P3 (HdrLayer.hlsl, Midtones and Wider)
RTB_API void RTB_HdrLook(float contrast, float depth, int byRegion, float wide)
{
    HdrLayer::g_contrast = std::isfinite(contrast) ? std::min(std::max(contrast, 1.0f), 3.0f) : 1.0f;
    HdrLayer::g_depth = std::isfinite(depth) ? std::min(std::max(depth, 0.1f), 8.0f) : 3.0f;
    HdrLayer::g_byRegion = byRegion;
    HdrLayer::g_wide = std::isfinite(wide) ? std::min(std::max(wide, 0.0f), 1.0f) : 0.0f;
}

// the HDR picture (the layer's size, 1 the paper white) and the SDR one after its film curve (an eighth); null: the SDR picture. With super
// resolution the first two at its inner size, and the SDR picture it was given (an eighth); else afterEffects null
RTB_API void RTB_HdrSources(ID3D11Resource* mapped, ID3D11Resource* afterCurve, ID3D11Resource* afterEffects)
{
    {
        std::lock_guard<std::mutex> lock(HdrLayer::g_mutex);
        HdrLayer::g_mapped = mapped;
        HdrLayer::g_afterCurve = afterCurve;
        HdrLayer::g_afterEffects = afterEffects;
    }
    HdrLayer::g_sources++;
}

RTB_API int RTB_HdrWhy(char* buffer, int capacity)
{
    std::lock_guard<std::mutex> lock(HdrLayer::g_mutex);
    return CopyText(HdrLayer::g_why, buffer, capacity);
}

RTB_API void RTB_HdrDump(const wchar_t* path)
{
    std::lock_guard<std::mutex> lock(HdrLayer::g_mutex);
    HdrLayer::g_dumpPath = path ? path : L"";
}

// since the last call: presents; per frame the render thread's ms in the event, its longest, of them in Present, the GPU's ms
RTB_API int RTB_HdrFigures(double* cpu, double* cpuMax, double* present, double* gpu)
{
    using namespace HdrLayer;
    const int n = g_presents.exchange(0), timed = g_gpuFrames.exchange(0);
    const double c = g_cpuSum.exchange(0.0), m = g_cpuMax.exchange(0.0), p = g_presentSum.exchange(0.0), g = g_gpuSum.exchange(0.0);
    if (cpu && cpuMax && present && gpu)
    {
        *cpu = n ? c / n : 0.0;
        *cpuMax = m;
        *present = n ? p / n : 0.0;
        *gpu = timed ? g / timed : 0.0;
    }
    return n;
}
