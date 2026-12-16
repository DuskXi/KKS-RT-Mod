// KKS RT Bridge, release prep: super resolution on our D3D12 device (docs/release/超分接入设计.md). Included by RTBridge.cpp inside
// its anonymous namespace, after the bridge's helpers (Bridge, Log, CHECK, CreateSharedTexture, Transition, WaitForFence).
//
// Step 0 found that a shrunk camera rect makes Unity render the whole frame, image effects included, at the inner size; the
// upscale is the image effect chain's last step (managed/SuperResolution.cs): its source (the finished picture at the inner
// size, after the film curve: not HDR), the bridge's depth copy (D3D reversed Z, the same inner size) and Unity's motion vectors
// go into shared textures, the D3D12 queue upscales them into a shared output at the screen's size, and Unity draws that to the
// screen. Backends: FSR 3.1 through AMD's signed loader DLL (amd_fidelityfx_loader_dx12.dll beside ours, an optional extra;
// FidelityFX SDK 2.x headers are MIT, the DLLs AMD's binary licence); a missing DLL leaves the backend unavailable.
//
// Threads: the main thread fills a ring slot (RTB_UpscaleFrame) and issues render event EventUpscaleBase + slot in the same
// frame; the render thread reads that slot. Sizes and the backend are atomics read on the render thread.

    constexpr int EventUpscaleBase = 200; // 200 .. 203: a ring of parameter slots
    constexpr int UpscaleRing = 4;

    struct UpscaleFrame
    {
        void* color = nullptr;  // ID3D11Texture2D: the inner-size picture (R16G16B16A16, one sample)
        void* motion = nullptr; // ID3D11Texture2D: Unity's motion vectors (R16G16), or null
        void* hdr = nullptr;    // ID3D11Texture2D: the HDR output's picture at the inner size (half floats; RTB_UpscaleHdrPicture), or null
        float jitterX = 0.0f, jitterY = 0.0f; // the sub-pixel offset the projection had (pixels)
        float motionScaleX = 0.0f, motionScaleY = 0.0f;
        float cameraNear = 0.1f, cameraFar = 1000.0f, fovY = 1.0f; // radians
        float frameMs = 16.0f, sharpness = 0.0f;
        int renderWidth = 0, renderHeight = 0;
        int reset = 0;
        // DLSS's constants (row major, no jitter; RTB_UpscaleCamera): view -> clip, clip -> view, clip -> last clip, last clip ->
        // clip, then the camera's position, up, right and forward, its aspect ratio
        float camera[4 * 16 + 4 * 3 + 1] = {};
        bool hasCamera = false;
    };

    UpscaleFrame g_upscaleFrames[UpscaleRing];
    std::mutex g_upscaleMutex;
    std::atomic<int> g_upscaleBackend{0};          // 0 off, 1 FSR, 2 DLSS
    // 2026-11-12: the user's choice whatever the camera (RTB_UpscaleWant; -1 not told yet): Streamline is loaded at init only
    // when DLSS is chosen. Its slInit and the DLSS query cost about 1.1 s at every start of the bridge (a start per scene)
    std::atomic<int> g_upscaleWanted{-1};
    std::atomic<int> g_upscaleQuality{0};          // 0 quality, 1 balanced, 2 performance, 3 ultra performance (DLSS's mode)
    // 2026-11-11: the motion vectors from the rays (ScreenMotionRayGen writes the upscaler's motion texture in the trace) instead
    // of Unity's (their pass draws every character again: 5 ms with seventeen)
    std::atomic<int> g_upscaleRayMotion{0};
    // 2026-11-11: a frame late: the upscale recorded at the start of the next frame's ray tracing submission (one hand-over a
    // frame between the game's device and ours instead of two: the second cost 9 ms with seventeen characters)
    std::atomic<int> g_upscaleLate{0};
    std::atomic<int> g_upscaleRayMotionFrames{0};
    std::atomic<int> g_upscaleJitterFlip{0};       // measurements: bit 0 / 1 DLSS's jitter y / x negated, bit 2 no upscale (the hand-over
                                                   // alone), bit 3 no flush before the hand-over
    std::atomic<int> g_upscaleDisplayWidth{0}, g_upscaleDisplayHeight{0};
    std::atomic<int> g_upscaleMaxRenderWidth{0}, g_upscaleMaxRenderHeight{0};
    std::atomic<int> g_upscaleStatus{0};           // 0 not yet, 1 ready, -1 the backend cannot run (no DLL, no context)
    std::atomic<void*> g_upscaleOutput{nullptr};   // the output's D3D11 shader resource view (Texture2D.CreateExternalTexture)
    std::atomic<int> g_upscaleOutputWidth{0}, g_upscaleOutputHeight{0};
    std::atomic<int> g_upscaleFrames_done{0};
    // 2026-11-13: whether a backend can never run in this process (its DLLs missing, Streamline would not start, DLSS not on this
    // GPU): the managed side then renders natively instead of stretching an inner-size picture (RTB_UpscaleUnavailable)
    std::atomic<int> g_dlssUnavailable{0};
    std::atomic<int> g_fsrUnavailable{0};
    // 2026-11-14 (review: an FSR context or texture that would not be made, or a dispatch that failed, left the stretched
    // inner-size picture for the rest of the session): FSR failed on the running bridge; cleared by a new bridge and by a new
    // quality (another inner size). RTB_UpscaleUnavailable(1) counts it, so the managed side renders natively meanwhile
    std::atomic<int> g_fsrBridgeFailed{0};

    // 2026-12-12 (the interface must say why, not only that it failed): the
    // last reason each backend (1 FSR, 2 DLSS) could not run, for RTB_UpscaleReason: a kind, the error code as the API gave it
    // and the log's own line. Cleared when the backend runs
    enum UpscaleWhyKind
    {
        WhyNone = 0,
        WhyMissingFile = 1,  // a DLL not beside the bridge
        WhyNotLoaded = 2,    // there, but Windows would not load it (error: GetLastError)
        WhyEntryPoints = 3,  // loaded, without the functions asked for (another version)
        WhySwitchedOff = 4,  // not in this build
        WhyInitFailed = 5,   // the vendor's own start failed (error: its result)
        WhyGpu = 6,          // the card, the driver or Windows not supported (error: sl::Result; versions below)
        WhyDeviceLost = 7,   // the D3D12 device was lost: off for the rest of the session
        WhySize = 8,         // the sizes or the mode refused (error: the API's result)
        WhyEvaluate = 9,     // a frame's upscale failed
        WhyStudio = 10,      // paused in the studio (StreamlineAllowed)
    };
    struct UpscaleWhy
    {
        int kind = WhyNone, error = 0;
        std::string text;
        int driver[6] = {}; // DLSS: the driver found and the driver asked for (major, minor, build each)
        int os[6] = {};     // and Windows
    };
    std::mutex g_upscaleWhyMutex;
    UpscaleWhy g_upscaleWhy[3];

    // a line in the log, kept as that backend's reason too
    void UpscaleBlocked(int backend, int kind, int error, const char* format, ...)
    {
        char text[768] = {};
        va_list args;
        va_start(args, format);
        vsnprintf(text, sizeof(text), format, args);
        va_end(args);
        Log("super resolution: %s", text);
        std::lock_guard<std::mutex> lock(g_upscaleWhyMutex);
        UpscaleWhy& w = g_upscaleWhy[backend == 2 ? 2 : 1];
        w.kind = kind;
        w.error = error;
        w.text = text;
    }

    void UpscaleRuns(int backend)
    {
        std::lock_guard<std::mutex> lock(g_upscaleWhyMutex);
        g_upscaleWhy[backend == 2 ? 2 : 1] = UpscaleWhy();
    }

    // a vendor DLL that did not load: not there, or there and refused by Windows
    void UpscaleDllFailed(int backend, const std::wstring& path, const char* name)
    {
        const DWORD error = GetLastError();
        const bool there = GetFileAttributesW(path.c_str()) != INVALID_FILE_ATTRIBUTES;
        if (there)
            UpscaleBlocked(backend, WhyNotLoaded, static_cast<int>(error), "%s not available (%s is beside the bridge but did not load: error %lu)",
                           backend == 2 ? "DLSS" : "FSR", name, error);
        else
            UpscaleBlocked(backend, WhyMissingFile, static_cast<int>(error), "%s not available (%s not beside the bridge: error %lu)",
                           backend == 2 ? "DLSS" : "FSR", name, error);
    }

    struct Upscaler
    {
        HMODULE module = nullptr;
        bool moduleTried = false;
        PfnFfxCreateContext createContext = nullptr;
        PfnFfxDestroyContext destroyContext = nullptr;
        PfnFfxDispatch dispatch = nullptr;
        ffxContext context = nullptr;
        int contextRenderWidth = 0, contextRenderHeight = 0, contextDisplayWidth = 0, contextDisplayHeight = 0;
        ComPtr<ID3D11Texture2D> color11, motion11, output11;
        ComPtr<ID3D12Resource> color12, motion12, output12;
        ComPtr<ID3D11ShaderResourceView> outputSrv; // what Unity's CreateExternalTexture takes on D3D11
        ComPtr<ID3D11Texture2D> depthIn11; // a frame late: the frame's depth kept (the ray tracing's copy is the next frame's by then)
        ComPtr<ID3D12Resource> depthIn12;
        bool pending = false; // a frame late: an upscale waiting for the next ray tracing submission
        UpscaleFrame pendingFrame;
        int pendingBackend = 0, pendingDisplayWidth = 0, pendingDisplayHeight = 0;
        bool pendingMotion = false;
        bool recordedInTrace = false; // a frame late: this trace submission carries an upscale (its fence below)
        UINT64 lateFence = 0;          // the submission that wrote the output last (Unity waits for it when it skips the trace's wait)
        int textureRenderWidth = 0, textureRenderHeight = 0, textureDisplayWidth = 0, textureDisplayHeight = 0;
        ComPtr<ID3D12CommandAllocator> allocators[FrameSlots];
        ComPtr<ID3D12GraphicsCommandList> list;
        UINT64 slotFence[FrameSlots] = {};
        UINT next = 0;
        // 2026-12-12 (docs/hdr): while the HDR output is on, its picture upscaled beside the SDR one: an FSR context (DLSS: a
        // viewport) of its own (its history), the same depth, motion vectors, jitter and command list. Only made then, let go of
        // when it ends
        ffxContext hdrContext = nullptr;
        ComPtr<ID3D11Texture2D> hdrColor11, hdrOutput11;
        ComPtr<ID3D12Resource> hdrColor12, hdrOutput12;
        ComPtr<ID3D11ShaderResourceView> hdrOutputSrv;
        int hdrBackend = 0;     // what they were made for
        bool hdrFailed = false; // not tried again on these textures
        bool hdrNow = false;    // this frame's command list upscales it
        bool hdrRestart = true; // the next one is the first since the HDR output went on: DLSS's history dropped
        bool hdrFresh = false;  // upscaled and not shown yet (HdrLayer.h clears it)
        std::string failure;
        int runningBackend = 0;
        int failedRenderWidth = 0, failedRenderHeight = 0, failedDisplayWidth = 0, failedDisplayHeight = 0; // a context that would not come
    };

    Upscaler g_upscaler;

    void FfxMessage(uint32_t type, const wchar_t* message)
    {
        char text[512] = {};
        WideCharToMultiByte(CP_UTF8, 0, message ? message : L"", -1, text, sizeof(text) - 1, nullptr, nullptr);
        Log("super resolution: FidelityFX %s: %s", type == FFX_API_MESSAGE_TYPE_ERROR ? "error" : "warning", text);
    }

    void UpscaleFail(const char* why)
    {
        if (g_upscaler.failure != why)
        {
            g_upscaler.failure = why;
            Log("super resolution: %s", why);
        }
        g_upscaleStatus = -1;
    }

    // the loader beside our own DLL (LoadLibraryEx with the altered search path: the upscaler DLL it loads is found there too)
    bool UpscaleLoadFsr()
    {
        Upscaler& u = g_upscaler;
        if (u.module)
            return true;
        if (u.moduleTried)
            return false;
        u.moduleTried = true;
        HMODULE self = nullptr;
        wchar_t path[MAX_PATH] = {};
        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                                reinterpret_cast<LPCWSTR>(&UpscaleLoadFsr), &self) ||
            GetModuleFileNameW(self, path, MAX_PATH) == 0)
        {
            UpscaleBlocked(1, WhyNotLoaded, static_cast<int>(GetLastError()), "FSR not available (the bridge's own folder could not be found)");
            g_fsrUnavailable = 1; // 2026-11-14 (review): never tried again, so it can never run in this process
            return false;
        }
        std::wstring dir(path);
        dir = dir.substr(0, dir.find_last_of(L"\\/") + 1);
        // the upscaler DLL first, by its full path: the loader loads its effects by file name later, which finds a module of that
        // name already in the process (the game's folder, not ours, is where it would search otherwise: ffxCreateContext 2)
        std::wstring effect = dir + L"amd_fidelityfx_upscaler_dx12.dll";
        if (!LoadLibraryExW(effect.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH))
        {
            UpscaleDllFailed(1, effect, "amd_fidelityfx_upscaler_dx12.dll");
            g_fsrUnavailable = 1;
            return false;
        }
        std::wstring loader = dir + L"amd_fidelityfx_loader_dx12.dll";
        u.module = LoadLibraryExW(loader.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
        if (!u.module)
        {
            UpscaleDllFailed(1, loader, "amd_fidelityfx_loader_dx12.dll");
            g_fsrUnavailable = 1;
            return false;
        }
        u.createContext = reinterpret_cast<PfnFfxCreateContext>(GetProcAddress(u.module, "ffxCreateContext"));
        u.destroyContext = reinterpret_cast<PfnFfxDestroyContext>(GetProcAddress(u.module, "ffxDestroyContext"));
        u.dispatch = reinterpret_cast<PfnFfxDispatch>(GetProcAddress(u.module, "ffxDispatch"));
        if (!u.createContext || !u.destroyContext || !u.dispatch)
        {
            UpscaleBlocked(1, WhyEntryPoints, 0, "FSR not available (amd_fidelityfx_loader_dx12.dll without the FidelityFX API entry points)");
            FreeLibrary(u.module);
            u.module = nullptr;
            g_fsrUnavailable = 1;
            return false;
        }
        Log("super resolution: FSR loader loaded");
        return true;
    }

    // the trace's question (render thread): the texture ScreenMotionRayGen writes this frame, or null
    ID3D12Resource* UpscaleRayMotionTarget(UINT width, UINT height)
    {
        const int backend = g_upscaleBackend.load();
        Upscaler& u = g_upscaler;
        if ((backend != 1 && backend != 2) || g_upscaleRayMotion.load() == 0 || !u.motion12 ||
            static_cast<int>(width) > u.textureRenderWidth || static_cast<int>(height) > u.textureRenderHeight)
            return nullptr;
        return u.motion12.Get();
    }

    // the GPU done with everything the upscaler recorded (before its textures or context go)
    void UpscaleIdle(Bridge& b)
    {
        Upscaler& u = g_upscaler;
        for (UINT64 v : u.slotFence)
            if (v != 0)
                WaitForFence(b, v);
        std::fill(std::begin(u.slotFence), std::end(u.slotFence), 0ull);
    }

    // the HDR picture's part let go of (the GPU done with it: UpscaleIdle before)
    void UpscaleDropHdr()
    {
        Upscaler& u = g_upscaler;
        if (u.hdrContext)
            u.destroyContext(&u.hdrContext, nullptr);
        u.hdrContext = nullptr;
        u.hdrBackend = 0;
        u.hdrColor11.Reset();
        u.hdrColor12.Reset();
        u.hdrOutput11.Reset();
        u.hdrOutput12.Reset();
        u.hdrOutputSrv.Reset();
        u.hdrFailed = u.hdrNow = u.hdrFresh = false;
        u.hdrRestart = true;
    }

    // 2026-11-12: idles for DLSS too (it has no FidelityFX context, but its textures are as much in flight). Before, only an FSR
    // context cleared the slots' fence values: with DLSS they outlived the device, and the first upscale on the bridge's next
    // device (a Studio scene switch makes one) waited for a value of the old device's fence that the new one would not reach for
    // minutes -- 2 s, "GPU did not reach fence value", the bridge stopped, and the same stale value on every device after it.
    void UpscaleDestroyContext(Bridge& b)
    {
        Upscaler& u = g_upscaler;
        UpscaleIdle(b);
        UpscaleDropHdr();
        if (u.context)
        {
            u.destroyContext(&u.context, nullptr);
            u.context = nullptr;
        }
        u.contextRenderWidth = u.contextRenderHeight = u.contextDisplayWidth = u.contextDisplayHeight = 0;
    }

    // called by Shutdown (the device goes): everything but the loaded module. Every fence value here belongs to the device that
    // goes (a new bridge's fence starts again at 0), so all of them are forgotten
    void UpscaleRelease(Bridge& b)
    {
        Upscaler& u = g_upscaler;
        UpscaleDestroyContext(b);
        u.runningBackend = 0;
        u.failure.clear();
        u.failedRenderWidth = u.failedRenderHeight = u.failedDisplayWidth = u.failedDisplayHeight = 0;
        g_upscaleOutput = nullptr;
        u.color11.Reset();
        u.color12.Reset();
        u.motion11.Reset();
        u.motion12.Reset();
        u.output11.Reset();
        u.output12.Reset();
        u.outputSrv.Reset();
        u.depthIn11.Reset();
        u.depthIn12.Reset();
        u.pending = false;
        u.textureRenderWidth = u.textureRenderHeight = u.textureDisplayWidth = u.textureDisplayHeight = 0;
        for (auto& a : u.allocators)
            a.Reset();
        u.list.Reset();
        // 2026-11-12 (a live test: ray tracing FAILED after a scene change with DLSS on): the slots' fence values belong to
        // this device's fence. DLSS has no FidelityFX context, so UpscaleDestroyContext never cleared them: the next device
        // (its fence counting from 0 again) waited 2 s for an old value like 46801 at the first upscale, gave up and stopped
        // the bridge - every restart the same, three times, then for good
        std::fill(std::begin(u.slotFence), std::end(u.slotFence), 0ull);
        u.next = 0;
        u.lateFence = 0;
        u.recordedInTrace = false;
        g_upscaleStatus = 0;
        g_fsrBridgeFailed = 0; // 2026-11-14: a new bridge tries FSR again
    }

    bool UpscaleEnsure(Bridge& b, int renderWidth, int renderHeight, int displayWidth, int displayHeight, bool fsr)
    {
        Upscaler& u = g_upscaler;
        if (!u.list)
        {
            for (auto& a : u.allocators)
                CHECK(b.dev12->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&a)));
            CHECK(b.dev12->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, u.allocators[0].Get(), nullptr, IID_PPV_ARGS(&u.list)));
            CHECK(u.list->Close());
        }
        // the inputs at the largest inner size so far (the context's too), the output at the screen's
        if (renderWidth > u.textureRenderWidth || renderHeight > u.textureRenderHeight || displayWidth != u.textureDisplayWidth ||
            displayHeight != u.textureDisplayHeight)
        {
            UpscaleDestroyContext(b);
            g_upscaleOutput = nullptr;
            u.color11.Reset();
            u.color12.Reset();
            u.motion11.Reset();
            u.motion12.Reset();
            u.output11.Reset();
            u.output12.Reset();
            u.outputSrv.Reset();
            u.depthIn11.Reset();
            u.depthIn12.Reset();
            u.pending = false;
            const UINT rw = static_cast<UINT>(std::max(renderWidth, u.textureRenderWidth)), rh = static_cast<UINT>(std::max(renderHeight, u.textureRenderHeight));
            if (!CreateSharedTexture(b, rw, rh, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE, u.color11, u.color12, nullptr) ||
                !CreateSharedTexture(b, rw, rh, DXGI_FORMAT_R16G16_FLOAT, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS, u.motion11,
                                     u.motion12, nullptr) ||
                !CreateSharedTexture(b, rw, rh, DXGI_FORMAT_R32_FLOAT, D3D11_BIND_SHADER_RESOURCE, u.depthIn11, u.depthIn12, nullptr) ||
                !CreateSharedTexture(b, static_cast<UINT>(displayWidth), static_cast<UINT>(displayHeight), DXGI_FORMAT_R16G16B16A16_FLOAT,
                                     D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS, u.output11, u.output12, &u.outputSrv))
                return false;
            u.textureRenderWidth = static_cast<int>(rw);
            u.textureRenderHeight = static_cast<int>(rh);
            u.textureDisplayWidth = displayWidth;
            u.textureDisplayHeight = displayHeight;
            g_upscaleOutputWidth = displayWidth;
            g_upscaleOutputHeight = displayHeight;
            g_upscaleOutput = u.outputSrv.Get();
            Log("super resolution: inputs %ux%u, output %dx%d", rw, rh, displayWidth, displayHeight);
        }
        if (fsr && !u.context)
        {
            if (u.failedRenderWidth == u.textureRenderWidth && u.failedRenderHeight == u.textureRenderHeight &&
                u.failedDisplayWidth == displayWidth && u.failedDisplayHeight == displayHeight)
                return false; // failed at these sizes already: not every frame again
            ffxCreateBackendDX12Desc backend = {};
            backend.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_BACKEND_DX12;
            backend.device = b.dev12.Get();
            ffxCreateContextDescUpscale desc = {};
            desc.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE;
            desc.header.pNext = &backend.header;
            // Unity on D3D: reversed Z; the picture is past the film curve (not HDR)
            desc.flags = FFX_UPSCALE_ENABLE_DEPTH_INVERTED;
            desc.maxRenderSize.width = static_cast<uint32_t>(u.textureRenderWidth);
            desc.maxRenderSize.height = static_cast<uint32_t>(u.textureRenderHeight);
            desc.maxUpscaleSize.width = static_cast<uint32_t>(displayWidth);
            desc.maxUpscaleSize.height = static_cast<uint32_t>(displayHeight);
            desc.fpMessage = FfxMessage;
            const ffxReturnCode_t rc = u.createContext(&u.context, &desc.header, nullptr);
            if (rc != FFX_API_RETURN_OK)
            {
                u.context = nullptr;
                u.failedRenderWidth = u.textureRenderWidth;
                u.failedRenderHeight = u.textureRenderHeight;
                u.failedDisplayWidth = displayWidth;
                u.failedDisplayHeight = displayHeight;
                UpscaleBlocked(1, WhySize, static_cast<int>(rc), "ffxCreateContext failed (%u) for %dx%d -> %dx%d", static_cast<unsigned>(rc),
                               u.textureRenderWidth, u.textureRenderHeight, displayWidth, displayHeight);
                return false;
            }
            u.contextRenderWidth = u.textureRenderWidth;
            u.contextRenderHeight = u.textureRenderHeight;
            u.contextDisplayWidth = displayWidth;
            u.contextDisplayHeight = displayHeight;
            Log("super resolution: FSR context for %dx%d -> %dx%d", u.contextRenderWidth, u.contextRenderHeight, displayWidth, displayHeight);
        }
        return true;
    }

    // the HDR picture's textures and context, at the SDR one's sizes (after UpscaleEnsure). False: the HDR output shows SDR
    bool UpscaleEnsureHdr(Bridge& b, int backend)
    {
        Upscaler& u = g_upscaler;
        if (u.hdrBackend != 0 && u.hdrBackend != backend)
        {
            UpscaleIdle(b);
            UpscaleDropHdr();
        }
        if (u.hdrFailed)
            return false;
        if (u.hdrBackend == backend)
            return true;
        u.hdrBackend = backend;
        u.hdrFailed = true;
        const UINT rw = static_cast<UINT>(u.textureRenderWidth), rh = static_cast<UINT>(u.textureRenderHeight);
        if (!CreateSharedTexture(b, rw, rh, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE, u.hdrColor11, u.hdrColor12, nullptr) ||
            !CreateSharedTexture(b, static_cast<UINT>(u.textureDisplayWidth), static_cast<UINT>(u.textureDisplayHeight), DXGI_FORMAT_R16G16B16A16_FLOAT,
                                 D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS, u.hdrOutput11, u.hdrOutput12, &u.hdrOutputSrv))
            return false;
        if (backend == 2)
        {
            u.hdrFailed = false;
            Log("super resolution: DLSS for the HDR picture too, %ux%u -> %dx%d", rw, rh, u.textureDisplayWidth, u.textureDisplayHeight);
            return true; // (its feature is made by its first evaluation)
        }
        ffxCreateBackendDX12Desc device = {};
        device.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_BACKEND_DX12;
        device.device = b.dev12.Get();
        ffxCreateContextDescUpscale desc = {};
        desc.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE;
        desc.header.pNext = &device.header;
        desc.flags = FFX_UPSCALE_ENABLE_DEPTH_INVERTED | FFX_UPSCALE_ENABLE_HIGH_DYNAMIC_RANGE; // linear light, 1 the paper white, highlights over it
        desc.maxRenderSize.width = rw;
        desc.maxRenderSize.height = rh;
        desc.maxUpscaleSize.width = static_cast<uint32_t>(u.textureDisplayWidth);
        desc.maxUpscaleSize.height = static_cast<uint32_t>(u.textureDisplayHeight);
        desc.fpMessage = FfxMessage;
        const ffxReturnCode_t rc = u.createContext(&u.hdrContext, &desc.header, nullptr);
        if (rc != FFX_API_RETURN_OK)
        {
            u.hdrContext = nullptr;
            Log("super resolution: no FSR context for the HDR picture (%u): the HDR output shows the SDR one", static_cast<unsigned>(rc));
            return false;
        }
        u.hdrFailed = false;
        Log("super resolution: FSR context for the HDR picture, %ux%u -> %dx%d", rw, rh, u.textureDisplayWidth, u.textureDisplayHeight);
        return true;
    }

    // ---- DLSS super resolution through NVIDIA Streamline (2026-11-11). Manual hooking: Streamline proxies nothing of the game's
    // DXGI / D3D11 or of our D3D12 device; slInit before our device is made, slSetD3DDevice after, then per frame a token, the
    // options, the constants, the tagged resources and the evaluation into our own command list (super resolution needs no
    // proxied queue or swap chain). Its garbage collection runs from a proxied Present we do not have: its resources are made
    // once per size, so nothing grows while the size stays. The DLLs (sl.interposer, sl.common, sl.dlss, nvngx_dlss) beside the
    // bridge; without them DLSS is unavailable and nothing of Streamline is loaded.
    // 2026-11-13 (a live test, keep-across-maps off: a bridge start per map): Streamline is initialised once per process
    // and never shut down. slShutdown crashed inside Streamline at a bridge restart (an access violation in sl.common.dll, at the
    // same place in all six minidumps Streamline wrote since 11-11, with sl.dlss.dll already unloaded), its state was left half
    // torn down, and every later slInit failed ("slInit must be called before any DXGI/D3D12/D3D11/Vulkan APIs are invoked",
    // eErrorInitNotCalled): DLSS gone for the rest of the session at the fifth restart. Now a bridge restart leaves Streamline and
    // the DLSS feature as they are (DlssDeviceGone); the process's exit is Streamline's shutdown.
    // (g_dlssUnavailable, at the top: the managed side renders natively when DLSS can never run in this process)

    struct Dlss
    {
        HMODULE module = nullptr;
        bool tried = false, initialised = false, deviceSet = false, supported = false;
        bool initFailed = false; // slInit failed: not tried again this process (it does not come back)
        int deviceGeneration = 0; // the device Streamline was given (g_deviceGeneration); 0 none yet. It takes no other
        // by viewport: 0 the picture, 1 the HDR output's (2026-12-12)
        bool evaluated[2] = {};          // DLSS evaluated on the running bridge
        bool newBridge[2] = {true, true}; // 2026-12-12: the next evaluation is a bridge's (or the HDR output's) first: the history dropped
        PFun_slInit* init = nullptr;
        PFun_slShutdown* shutdown = nullptr;
        PFun_slSetD3DDevice* setDevice = nullptr;
        PFun_slIsFeatureSupported* isSupported = nullptr;
        PFun_slGetFeatureRequirements* requirements = nullptr; // 2026-12-12: the driver asked for (may be missing: not needed)
        PFun_slGetFeatureFunction* featureFunction = nullptr;
        PFun_slGetNewFrameToken* newFrame = nullptr;
        PFun_slSetConstants* setConstants = nullptr;
        PFun_slSetTagForFrame* setTags = nullptr;
        PFun_slEvaluateFeature* evaluate = nullptr;
        PFun_slFreeResources* freeResources = nullptr;
        PFun_slDLSSSetOptions* setOptions = nullptr;
        std::wstring dir;
        uint32_t frame = 0;
        int optionsWidth[2] = {}, optionsHeight[2] = {}, optionsMode[2] = {-1, -1};
        float lastCamera[4 * 16] = {};
    };

    Dlss g_dlss;

    void DlssLog(sl::LogType type, const char* message)
    {
        if (type == sl::LogType::eError || type == sl::LogType::eWarn)
        {
            std::string text(message ? message : "");
            while (!text.empty() && (text.back() == '\n' || text.back() == '\r'))
                text.pop_back();
            Log("super resolution: Streamline %s: %s", type == sl::LogType::eError ? "error" : "warning", text.c_str());
        }
    }

    // 2026-12-13: CharaStudio.exe, not the game
    bool InStudioProcess()
    {
        static const bool studio = [] {
            wchar_t path[MAX_PATH] = {};
            const DWORD n = GetModuleFileNameW(nullptr, path, MAX_PATH);
            const std::wstring exe(path, n);
            const size_t cut = exe.find_last_of(L"\\/");
            return _wcsicmp(exe.c_str() + (cut == std::wstring::npos ? 0 : cut + 1), L"CharaStudio.exe") == 0;
        }();
        return studio;
    }

    // 2026-12-12: allowed unless KKSRT_STREAMLINE=0 (DlssPreInit: off by default from 2026-11-14 to then)
    // 2026-12-13: not in the studio either, until the one hang seen there is explained (2026-12-12 19:16:59, the first frame after a
    // 14 GB scene made way, the game 4.8 GB over its video memory; nothing says it was DLSS); KKSRT_STREAMLINE=1 allows it there too
    // (the runs that look for it: studio_scene_loop.py)
    bool StreamlineAllowed()
    {
        char value[8] = {};
        const bool set = GetEnvironmentVariableA("KKSRT_STREAMLINE", value, sizeof(value)) > 0;
        if (set && (value[0] == '0' || value[0] == '1'))
            return value[0] == '1';
        return !InStudioProcess();
    }

    // why StreamlineAllowed says no
    int StreamlineWhy()
    {
        char value[8] = {};
        return GetEnvironmentVariableA("KKSRT_STREAMLINE", value, sizeof(value)) > 0 && value[0] == '0' ? WhySwitchedOff : WhyStudio;
    }

    // before our D3D12 device is made (Init): Streamline loaded and initialised when its DLLs are beside the bridge
    void DlssPreInit()
    {
        Dlss& d = g_dlss;
        if (d.initialised || d.initFailed)
            return;
        if (g_upscaleWanted.load() == 0 || g_upscaleWanted.load() == 1)
            return; // DLSS not chosen: no Streamline (choosing it later starts the bridge again: SuperResolution.cs)
        // 2026-11-14 - 2026-12-12 Streamline was not loaded at all: a kept device seemed to hang the GPU (three route runs, the
        // shadow pass right after the top level's build). 2026-12-12: the hangs looked at came in frames traced with the camera
        // there and no mesh, not from the device (g_emptyScene, RTBridge.cpp), so DLSS is on again; KKSRT_STREAMLINE=0 turns it off
        if (!StreamlineAllowed())
        {
            if (!d.tried)
            {
                const int why = StreamlineWhy();
                UpscaleBlocked(2, why, 0, why == WhySwitchedOff ? "DLSS is switched off by the environment variable KKSRT_STREAMLINE=0"
                                                                : "DLSS is paused in the studio: one GPU hang after a scene change is not explained yet");
            }
            d.tried = true;
            g_dlssUnavailable = 1;
            return;
        }
        if (!d.tried)
        {
            d.tried = true;
            HMODULE self = nullptr;
            wchar_t path[MAX_PATH] = {};
            if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                                    reinterpret_cast<LPCWSTR>(&DlssPreInit), &self) ||
                GetModuleFileNameW(self, path, MAX_PATH) == 0)
                return;
            d.dir = path;
            d.dir = d.dir.substr(0, d.dir.find_last_of(L"\\/"));
            std::wstring interposer = d.dir + L"\\sl.interposer.dll";
            if (GetFileAttributesW(interposer.c_str()) == INVALID_FILE_ATTRIBUTES)
            {
                UpscaleBlocked(2, WhyMissingFile, 0, "DLSS not available (sl.interposer.dll not beside the bridge)");
                g_dlssUnavailable = 1;
                return;
            }
            d.module = LoadLibraryExW(interposer.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
            if (!d.module)
            {
                UpscaleDllFailed(2, interposer, "sl.interposer.dll");
                g_dlssUnavailable = 1;
                return;
            }
#define SL_GET(field, name) d.field = reinterpret_cast<decltype(d.field)>(GetProcAddress(d.module, name))
            SL_GET(init, "slInit");
            SL_GET(shutdown, "slShutdown");
            SL_GET(setDevice, "slSetD3DDevice");
            SL_GET(isSupported, "slIsFeatureSupported");
            SL_GET(requirements, "slGetFeatureRequirements");
            SL_GET(featureFunction, "slGetFeatureFunction");
            SL_GET(newFrame, "slGetNewFrameToken");
            SL_GET(setConstants, "slSetConstants");
            SL_GET(setTags, "slSetTagForFrame");
            SL_GET(evaluate, "slEvaluateFeature");
            SL_GET(freeResources, "slFreeResources");
#undef SL_GET
            if (!d.init || !d.shutdown || !d.setDevice || !d.isSupported || !d.featureFunction || !d.newFrame || !d.setConstants ||
                !d.setTags || !d.evaluate || !d.freeResources)
            {
                UpscaleBlocked(2, WhyEntryPoints, 0, "DLSS not available (sl.interposer.dll without the Streamline entry points)");
                FreeLibrary(d.module);
                d.module = nullptr;
                g_dlssUnavailable = 1;
                return;
            }
        }
        if (!d.module)
            return;
        static const sl::Feature features[] = {sl::kFeatureDLSS};
        const wchar_t* paths[] = {d.dir.c_str()};
        sl::Preferences pref{};
        pref.showConsole = false;
        pref.logLevel = sl::LogLevel::eDefault;
        pref.pathsToPlugins = paths;
        pref.numPathsToPlugins = 1;
        pref.pathToLogsAndData = nullptr;
        pref.logMessageCallback = DlssLog;
        // manual hooking: nothing of the game's DXGI / D3D11 is proxied; no updates fetched over the network
        // (slSetTagForFrame wants frame-based resource tagging on)
        pref.flags = sl::PreferenceFlags::eDisableCLStateTracking | sl::PreferenceFlags::eUseManualHooking |
                     sl::PreferenceFlags::eUseFrameBasedResourceTagging;
        pref.featuresToLoad = features;
        pref.numFeaturesToLoad = 1;
        pref.engine = sl::EngineType::eUnity;
        pref.engineVersion = "2019.4";
        pref.projectId = "6f1c2a3e-5b7d-4c88-9e21-4a3d7b9c0e15"; // the bridge's own project id (any fixed GUID)
        pref.renderAPI = sl::RenderAPI::eD3D12;
        const sl::Result r = d.init(pref, sl::kSDKVersion);
        if (r != sl::Result::eOk)
        {
            UpscaleBlocked(2, WhyInitFailed, static_cast<int>(r), "slInit failed (%d): DLSS off for the rest of this session (the game renders at its own resolution)",
                static_cast<int>(r));
            d.initFailed = true;
            g_dlssUnavailable = 1;
            return;
        }
        d.initialised = true;
        Log("super resolution: Streamline initialised (DLSS plugin from the bridge's folder; once for the whole session)");
    }

    // after our D3D12 device is made: Streamline told of it, DLSS asked for on its adapter
    void DlssDeviceReady(Bridge& b)
    {
        Dlss& d = g_dlss;
        if (!d.initialised || d.deviceSet)
            return;
        // 2026-11-13: Streamline keeps the device it was first given and refuses any other (g_keptDevice, RTBridge.cpp): the
        // same device again (a bridge restart) needs no new slSetD3DDevice - DLSS is asked for afresh on the first frame; a new
        // device (the old one was lost) cannot have DLSS this session
        const int generation = g_deviceGeneration.load();
        if (d.deviceGeneration == generation)
        {
            d.deviceSet = true;
            d.supported = d.setOptions != nullptr;
            Log("super resolution: DLSS kept on the same device (Streamline as it was)");
            return;
        }
        if (d.deviceGeneration != 0)
        {
            UpscaleBlocked(2, WhyDeviceLost, 0, "a new D3D12 device (the bridge started again): Streamline takes no second device, DLSS off for the "
                "rest of this session (the game renders at its own resolution)");
            g_dlssUnavailable = 1;
            return;
        }
        const sl::Result set = d.setDevice(b.dev12.Get());
        if (set != sl::Result::eOk)
        {
            UpscaleBlocked(2, WhyInitFailed, static_cast<int>(set), "slSetD3DDevice failed (%d): DLSS off for the rest of this session", static_cast<int>(set));
            g_dlssUnavailable = 1;
            return;
        }
        d.deviceSet = true;
        d.deviceGeneration = generation;
        LUID luid = b.dev12->GetAdapterLuid();
        sl::AdapterInfo adapter{};
        adapter.deviceLUID = reinterpret_cast<uint8_t*>(&luid);
        adapter.deviceLUIDSizeInBytes = sizeof(LUID);
        const sl::Result supported = d.isSupported(sl::kFeatureDLSS, adapter);
        d.supported = supported == sl::Result::eOk;
        void* fn = nullptr;
        if (d.supported && d.featureFunction(sl::kFeatureDLSS, "slDLSSSetOptions", fn) == sl::Result::eOk)
            d.setOptions = reinterpret_cast<PFun_slDLSSSetOptions*>(fn);
        d.supported = d.supported && d.setOptions != nullptr;
        if (d.supported)
            Log("super resolution: DLSS supported on this GPU (%d)", static_cast<int>(supported));
        else
        {
            g_dlssUnavailable = 1;
            // the versions Streamline itself found and asks for (2026-12-12): the interface names the driver to install
            UpscaleWhy w;
            sl::FeatureRequirements needs{};
            if (d.requirements && d.requirements(sl::kFeatureDLSS, needs) == sl::Result::eOk)
            {
                const sl::Version versions[4] = {needs.driverVersionDetected, needs.driverVersionRequired, needs.osVersionDetected, needs.osVersionRequired};
                for (int i = 0; i < 4; i++)
                {
                    int* to = (i < 2 ? w.driver : w.os) + (i % 2) * 3;
                    to[0] = static_cast<int>(versions[i].major);
                    to[1] = static_cast<int>(versions[i].minor);
                    to[2] = static_cast<int>(versions[i].build);
                }
            }
            UpscaleBlocked(2, supported == sl::Result::eOk ? WhyEntryPoints : supported == sl::Result::eErrorNoPlugins ||
                                  supported == sl::Result::eErrorFeatureMissing || supported == sl::Result::eErrorFeatureFailedToLoad ||
                                  supported == sl::Result::eErrorNGXFailed ? WhyInitFailed : WhyGpu, static_cast<int>(supported),
                           "DLSS not supported on this GPU (%d); driver %d.%d, %d.%d asked for", static_cast<int>(supported), w.driver[0], w.driver[1],
                           w.driver[3], w.driver[4]);
            std::lock_guard<std::mutex> lock(g_upscaleWhyMutex);
            std::copy(std::begin(w.driver), std::end(w.driver), std::begin(g_upscaleWhy[2].driver));
            std::copy(std::begin(w.os), std::end(w.os), std::begin(g_upscaleWhy[2].os));
        }
    }

    // the bridge stops; Streamline stays up, and since 2026-12-12 the DLSS feature too: the next bridge starts on the same device
    // (Streamline holds it) and goes on with it, its history dropped on the first frame. Until then slFreeResources was called
    // here, but Streamline gives freed resources up from its proxied Present, which we do not have: every bridge start left one
    // more DLSS feature on the card (11.4 GB after eight rounds of map changes, about 400 MB a start). The HDR output's viewport
    // is kept for the same reason when HDR is switched off
    void DlssDeviceGone()
    {
        Dlss& d = g_dlss;
        if (!d.initialised || !d.deviceSet)
            return;
        d.evaluated[0] = d.evaluated[1] = false;
        // supported again when the next bridge is on the same device (DlssDeviceReady); slDLSSSetOptions stays valid while
        // Streamline is up, and the options are set again on the next bridge's first frame
        d.deviceSet = false;
        d.supported = false;
        for (int i = 0; i < 2; i++)
        {
            d.optionsWidth[i] = d.optionsHeight[i] = 0;
            d.optionsMode[i] = -1;
            d.newBridge[i] = true;
        }
    }

    // 2026-11-13: the device was lost. D3D12 hands back an adapter's existing device while anything holds it, and Streamline
    // holds the one it was given: left up, every new start got the removed device back (D3D12CreateDevice 887A0006, 316
    // times in 20 minutes on the route) and the ray tracing never came back. So Streamline is shut down here - the only way
    // it lets go - and not started again this session (slInit after a shutdown failed, and the shutdown itself crashed inside
    // Streamline at times: a crash there is caught by its own handler, and DLSS is off from here on either way). The game
    // renders natively after it (g_dlssUnavailable)
    // slShutdown in a structured-exception guard of its own (2026-11-14, review: it can fault inside Streamline; uncaught here
    // the fault went to the render event's guard, the bridge's stop ended halfway and the state stayed Failed for good)
    bool GuardedSlShutdown(PFun_slShutdown* shutdown)
    {
        __try
        {
            shutdown();
            return true;
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            return false;
        }
    }

    void DlssDeviceLost()
    {
        Dlss& d = g_dlss;
        if (!d.initialised)
            return;
        UpscaleBlocked(2, WhyDeviceLost, 0, "the device was lost: Streamline shut down so that it lets the device go; DLSS off for the rest of "
            "this session");
        // the flags first: whatever the shutdown does, DLSS is off from here on
        PFun_slShutdown* shutdown = d.shutdown;
        d.initialised = false;
        d.initFailed = true;
        d.deviceSet = false;
        d.supported = false;
        d.setOptions = nullptr;
        d.evaluated[0] = d.evaluated[1] = false;
        g_dlssUnavailable = 1;
        if (shutdown && !GuardedSlShutdown(shutdown))
            Log("super resolution: slShutdown faulted inside Streamline (caught; DLSS stays off, the bridge goes on stopping)");
    }

    // a frame DLSS refused: said once for each result and size (2026-12-12; the frames go on failing)
    void DlssFrameFailed(int kind, int result, const char* call, const UpscaleFrame& f, int displayWidth, int displayHeight)
    {
        static int last[6] = {};
        const int now[6] = {kind, result, f.renderWidth, f.renderHeight, displayWidth, displayHeight};
        if (std::equal(std::begin(now), std::end(now), std::begin(last)) && g_upscaleWhy[2].kind == kind)
            return;
        std::copy(std::begin(now), std::end(now), std::begin(last));
        UpscaleBlocked(2, kind, result, "DLSS: %s returned %d for %dx%d -> %dx%d", call, result, f.renderWidth, f.renderHeight, displayWidth, displayHeight);
    }

    // records DLSS into the upscaler's command list: the picture (which 0), or the HDR output's (1: over 1.0 in its highlights; a
    // failure there only leaves the HDR output with the SDR picture); the inputs in NON_PIXEL_SHADER_RESOURCE, the output in
    // UNORDERED_ACCESS
    bool DlssEvaluate(Bridge& /*b*/, ID3D12GraphicsCommandList* list, ID3D12Resource* depthResource, const UpscaleFrame& f, int displayWidth,
                      int displayHeight, int which = 0)
    {
        Dlss& d = g_dlss;
        Upscaler& u = g_upscaler;
        auto failed = [&](int kind, int result, const char* call) {
            if (which == 0)
                DlssFrameFailed(kind, result, call, f, displayWidth, displayHeight);
            else // (not tried again: hdrFailed)
                Log("super resolution: DLSS of the HDR picture: %s returned %d: the HDR output shows the SDR one", call, result);
        };
        sl::FrameToken* token = nullptr;
        const uint32_t index = d.frame++;
        if (d.newFrame(token, &index) != sl::Result::eOk || !token)
            return false;
        sl::ViewportHandle viewport(static_cast<uint32_t>(which));
        const int quality = g_upscaleQuality.load();
        const sl::DLSSMode mode = quality == 1 ? sl::DLSSMode::eBalanced : quality == 2 ? sl::DLSSMode::eMaxPerformance :
                                  quality == 3 ? sl::DLSSMode::eUltraPerformance : sl::DLSSMode::eMaxQuality;
        if (d.optionsWidth[which] != displayWidth || d.optionsHeight[which] != displayHeight || d.optionsMode[which] != static_cast<int>(mode))
        {
            sl::DLSSOptions options{};
            options.mode = mode;
            options.outputWidth = static_cast<uint32_t>(displayWidth);
            options.outputHeight = static_cast<uint32_t>(displayHeight);
            options.colorBuffersHDR = which == 1 ? sl::Boolean::eTrue : sl::Boolean::eFalse; // the picture: past the film curve
            options.useAutoExposure = sl::Boolean::eTrue;
            const sl::Result set = d.setOptions(viewport, options);
            if (set != sl::Result::eOk)
            {
                failed(WhySize, static_cast<int>(set), "slDLSSSetOptions");
                return false;
            }
            d.optionsWidth[which] = displayWidth;
            d.optionsHeight[which] = displayHeight;
            d.optionsMode[which] = static_cast<int>(mode);
            Log("super resolution: DLSS options set%s (mode %d, %dx%d)", which == 1 ? " for the HDR picture" : "", static_cast<int>(mode), displayWidth, displayHeight);
        }
        sl::Constants c{};
        auto matrix = [&](int k, sl::float4x4& m) {
            for (int r = 0; r < 4; r++)
                m[r] = sl::float4(f.camera[k * 16 + r * 4], f.camera[k * 16 + r * 4 + 1], f.camera[k * 16 + r * 4 + 2], f.camera[k * 16 + r * 4 + 3]);
        };
        matrix(0, c.cameraViewToClip);
        matrix(1, c.clipToCameraView);
        matrix(2, c.clipToPrevClip);
        matrix(3, c.prevClipToClip);
        for (int r = 0; r < 4; r++)
            c.clipToLensClip[r] = sl::float4(r == 0 ? 1.0f : 0.0f, r == 1 ? 1.0f : 0.0f, r == 2 ? 1.0f : 0.0f, r == 3 ? 1.0f : 0.0f);
        const float* v = f.camera + 64;
        c.cameraPos = sl::float3(v[0], v[1], v[2]);
        c.cameraUp = sl::float3(v[3], v[4], v[5]);
        c.cameraRight = sl::float3(v[6], v[7], v[8]);
        c.cameraFwd = sl::float3(v[9], v[10], v[11]);
        c.cameraAspectRatio = v[12];
        const int flip = g_upscaleJitterFlip.load();
        c.jitterOffset = sl::float2((flip & 2) ? -f.jitterX : f.jitterX, (flip & 1) ? -f.jitterY : f.jitterY);
        // Unity's motion vectors: now minus then, in screen UV; Streamline wants then minus now, normalised
        c.mvecScale = sl::float2(-1.0f, -1.0f);
        // 2026-11-13 (measurements, the debug bits): 64 the motion vectors read as zero (a still scene's true motion), 128 the
        // history dropped every frame (what the upscaler gives from the frame alone)
        const int bits = g_upscaleJitterFlip.load();
        if (bits & 64)
            c.mvecScale = sl::float2(0.0f, 0.0f);
        c.cameraPinholeOffset = sl::float2(0.0f, 0.0f);
        c.cameraNear = f.cameraNear;
        c.cameraFar = f.cameraFar;
        c.cameraFOV = f.fovY;
        c.depthInverted = sl::Boolean::eTrue;
        c.cameraMotionIncluded = sl::Boolean::eTrue;
        c.motionVectors3D = sl::Boolean::eFalse;
        c.reset = (f.reset || d.newBridge[which] || (which == 1 && u.hdrRestart) || (bits & 128)) ? sl::Boolean::eTrue : sl::Boolean::eFalse;
        if (d.setConstants(c, *token, viewport) != sl::Result::eOk)
            return false;
        sl::Resource color(sl::ResourceType::eTex2d, which == 1 ? u.hdrColor12.Get() : u.color12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
        sl::Resource depth(sl::ResourceType::eTex2d, depthResource, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
        sl::Resource motion(sl::ResourceType::eTex2d, u.motion12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
        sl::Resource output(sl::ResourceType::eTex2d, which == 1 ? u.hdrOutput12.Get() : u.output12.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        sl::Extent inner{0, 0, static_cast<uint32_t>(f.renderWidth), static_cast<uint32_t>(f.renderHeight)};
        sl::Extent screen{0, 0, static_cast<uint32_t>(displayWidth), static_cast<uint32_t>(displayHeight)};
        sl::ResourceTag tags[] = {
            sl::ResourceTag(&color, sl::kBufferTypeScalingInputColor, sl::ResourceLifecycle::eValidUntilEvaluate, &inner),
            sl::ResourceTag(&depth, sl::kBufferTypeDepth, sl::ResourceLifecycle::eValidUntilEvaluate, &inner),
            sl::ResourceTag(&motion, sl::kBufferTypeMotionVectors, sl::ResourceLifecycle::eValidUntilEvaluate, &inner),
            sl::ResourceTag(&output, sl::kBufferTypeScalingOutputColor, sl::ResourceLifecycle::eValidUntilEvaluate, &screen)};
        if (d.setTags(*token, viewport, tags, 4, list) != sl::Result::eOk)
            return false;
        const sl::BaseStructure* inputs[] = {&viewport};
        d.evaluated[which] = true; // from here on the feature may exist on this device
        const sl::Result done = d.evaluate(sl::kFeatureDLSS, *token, inputs, 1, list);
        if (done != sl::Result::eOk)
            failed(WhyEvaluate, static_cast<int>(done), "slEvaluateFeature");
        else
        {
            d.newBridge[which] = false;
            if (which == 1)
                u.hdrRestart = false;
        }
        return done == sl::Result::eOk;
    }

    // the upscale recorded into a command list (the upscaler's own, or a frame late the ray tracing's): the inputs read, the output
    // written, every one back in COMMON after
    bool UpscaleRecord(Bridge& b, ID3D12GraphicsCommandList* list, const UpscaleFrame& f, int backend, int displayWidth, int displayHeight,
                       bool motion, ID3D12Resource* depthResource, int debug)
    {
        Upscaler& u = g_upscaler;
        D3D12_RESOURCE_BARRIER before[4] = {
            Transition(u.color12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE),
            Transition(u.motion12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE),
            Transition(depthResource, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE),
            Transition(u.output12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS)};
        list->ResourceBarrier(4, before);
        const bool hdr = u.hdrNow && (debug & 4) == 0;
        u.hdrNow = false;
        if (hdr)
        {
            const D3D12_RESOURCE_BARRIER in[2] = {
                Transition(u.hdrColor12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE),
                Transition(u.hdrOutput12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS)};
            list->ResourceBarrier(2, in);
        }

        bool ok = true;
        if (debug & 4)
        {
            // a measurement: the hand-over alone (copies, fences, an empty list); the output stays as it was
        }
        else if (backend == 1)
        {
            ffxDispatchDescUpscale d = {};
            d.header.type = FFX_API_DISPATCH_DESC_TYPE_UPSCALE;
            d.commandList = list;
            d.color = ffxApiGetResourceDX12(u.color12.Get(), FFX_API_RESOURCE_STATE_COMPUTE_READ);
            d.depth = ffxApiGetResourceDX12(depthResource, FFX_API_RESOURCE_STATE_COMPUTE_READ);
            d.motionVectors = ffxApiGetResourceDX12(u.motion12.Get(), FFX_API_RESOURCE_STATE_COMPUTE_READ);
            d.output = ffxApiGetResourceDX12(u.output12.Get(), FFX_API_RESOURCE_STATE_UNORDERED_ACCESS);
            // 2026-11-12: the same measurement bits as DLSS's (1 y, 2 x negated as told to the upscaler)
            const int fsrFlip = g_upscaleJitterFlip.load();
            d.jitterOffset.x = (fsrFlip & 2) ? -f.jitterX : f.jitterX;
            d.jitterOffset.y = (fsrFlip & 1) ? -f.jitterY : f.jitterY;
            const bool zeroMotion = (g_upscaleJitterFlip.load() & 64) != 0; // 2026-11-13: the measurement bits (as DLSS's)
            d.motionVectorScale.x = motion && !zeroMotion ? f.motionScaleX : 0.0f;
            d.motionVectorScale.y = motion && !zeroMotion ? f.motionScaleY : 0.0f;
            d.renderSize.width = static_cast<uint32_t>(f.renderWidth);
            d.renderSize.height = static_cast<uint32_t>(f.renderHeight);
            d.upscaleSize.width = static_cast<uint32_t>(displayWidth);
            d.upscaleSize.height = static_cast<uint32_t>(displayHeight);
            d.enableSharpening = f.sharpness > 0.0f;
            d.sharpness = std::min(std::max(f.sharpness, 0.0f), 1.0f);
            d.frameTimeDelta = f.frameMs;
            d.preExposure = 1.0f;
            d.reset = f.reset != 0 || (g_upscaleJitterFlip.load() & 128) != 0;
            // inverted depth: near and far swapped (FidelityFX's convention)
            d.cameraNear = f.cameraFar;
            d.cameraFar = f.cameraNear;
            d.cameraFovAngleVertical = f.fovY;
            d.viewSpaceToMetersFactor = 1.0f;
            d.flags = 0;
            MarkList(list, b.frameIndex, "upscale (FSR)"); // 2026-12-12
            const ffxReturnCode_t rc = u.dispatch(&u.context, &d.header);
            ok = rc == FFX_API_RETURN_OK;
            if (!ok)
                UpscaleBlocked(1, WhyEvaluate, static_cast<int>(rc), "ffxDispatch returned %u for %dx%d -> %dx%d", static_cast<unsigned>(rc), f.renderWidth,
                               f.renderHeight, displayWidth, displayHeight);
            if (hdr)
            {
                // the HDR output's picture, with everything else the same; a failure here leaves the SDR one as it is
                d.color = ffxApiGetResourceDX12(u.hdrColor12.Get(), FFX_API_RESOURCE_STATE_COMPUTE_READ);
                d.output = ffxApiGetResourceDX12(u.hdrOutput12.Get(), FFX_API_RESOURCE_STATE_UNORDERED_ACCESS);
                const ffxReturnCode_t hdrRc = u.dispatch(&u.hdrContext, &d.header);
                u.hdrFresh = hdrRc == FFX_API_RETURN_OK;
                if (!u.hdrFresh)
                {
                    u.hdrFailed = true;
                    Log("super resolution: ffxDispatch of the HDR picture returned %u: the HDR output shows the SDR one", static_cast<unsigned>(hdrRc));
                }
            }
        }
        else
        {
            MarkList(list, b.frameIndex, "upscale (DLSS)"); // 2026-12-12
            ok = DlssEvaluate(b, list, depthResource, f, displayWidth, displayHeight);
            if (hdr && ok)
            {
                u.hdrFresh = DlssEvaluate(b, list, depthResource, f, displayWidth, displayHeight, 1);
                u.hdrFailed = !u.hdrFresh;
            }
        }
        if (hdr)
        {
            const D3D12_RESOURCE_BARRIER out[2] = {
                Transition(u.hdrColor12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON),
                Transition(u.hdrOutput12.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON)};
            list->ResourceBarrier(2, out);
        }

        D3D12_RESOURCE_BARRIER after[4] = {
            Transition(u.color12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON),
            Transition(u.motion12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON),
            Transition(depthResource, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON),
            Transition(u.output12.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON)};
        list->ResourceBarrier(4, after);
        return ok;
    }

    // a frame late (the trace, after its list's reset, before it sets its own state): the upscale of the frame before. Unity waits
    // for this submission anyway (the rays), so its output is there when the frame's image effects draw it
    void UpscaleRecordPending(Bridge& b, ID3D12GraphicsCommandList* list)
    {
        Upscaler& u = g_upscaler;
        if (!u.pending)
            return;
        u.pending = false;
        if (!u.depthIn12 || !u.color12 || !u.output12 || (u.pendingBackend == 1 && !u.context))
            return;
        const int debug = g_upscaleJitterFlip.load();
        const bool ok = UpscaleRecord(b, list, u.pendingFrame, u.pendingBackend, u.pendingDisplayWidth, u.pendingDisplayHeight, u.pendingMotion,
                                      u.depthIn12.Get(), debug);
        if (!ok)
        {
            UpscaleFail(u.pendingBackend == 1 ? "ffxDispatch failed" : "DLSS evaluation failed (see Streamline's messages)");
            if (u.pendingBackend == 1)
                g_fsrBridgeFailed = 1;
            return;
        }
        if (g_upscaleStatus.load() != 1 || u.runningBackend != u.pendingBackend)
            Log("super resolution: %s running a frame late (%dx%d -> %dx%d)", u.pendingBackend == 1 ? "FSR" : "DLSS", u.pendingFrame.renderWidth,
                u.pendingFrame.renderHeight, u.pendingDisplayWidth, u.pendingDisplayHeight);
        u.runningBackend = u.pendingBackend;
        u.recordedInTrace = true;
        if (g_upscaleStatus.load() != 1)
            UpscaleRuns(u.pendingBackend);
        g_upscaleStatus = 1;
        u.failure.clear();
        g_upscaleFrames_done++;
    }

    // the trace after its signal: the fence of the submission that carried the upscale
    void UpscaleTraceSubmitted(UINT64 fence)
    {
        Upscaler& u = g_upscaler;
        if (u.recordedInTrace)
            u.lateFence = fence;
        u.recordedInTrace = false;
    }

    // the render event: Unity's picture and motion vectors into the shared inputs, FSR on the D3D12 queue, Unity waits for it
    bool Upscale(Bridge& b, int slot)
    {
        UpscaleFrame f;
        {
            std::lock_guard<std::mutex> lock(g_upscaleMutex);
            f = g_upscaleFrames[slot];
        }
        const int backend = g_upscaleBackend.load();
        const int displayWidth = g_upscaleDisplayWidth.load(), displayHeight = g_upscaleDisplayHeight.load();
        if ((backend != 1 && backend != 2) || !f.color || f.renderWidth <= 0 || f.renderHeight <= 0 || displayWidth <= 0 || displayHeight <= 0)
            return true;
        if (backend == 1 && !UpscaleLoadFsr())
        {
            UpscaleFail("FSR not available (the loader DLL is missing)");
            return true;
        }
        if (backend == 2 && (!g_dlss.supported || !f.hasCamera))
        {
            UpscaleFail(g_dlss.supported ? "DLSS: no camera constants" : "DLSS not available (no Streamline DLLs, or not supported on this GPU)");
            return true;
        }
        if (!b.depth12 || !b.depth11)
        {
            UpscaleFail("no depth copy yet (the ray tracing is not running)");
            return true;
        }
        if (!UpscaleEnsure(b, f.renderWidth, f.renderHeight, displayWidth, displayHeight, backend == 1))
        {
            UpscaleFail(backend == 1 ? "could not set up FSR (see above): the game renders at its own resolution on this bridge"
                                     : "could not set up the upscaler's textures (see above)");
            if (backend == 1)
                g_fsrBridgeFailed = 1;
            return true;
        }
        Upscaler& u = g_upscaler;
        // the inputs: the picture (and the motion vectors) as Unity made them, the region of the inner size
        ComPtr<ID3D11Texture2D> color;
        if (FAILED(static_cast<ID3D11Resource*>(f.color)->QueryInterface(IID_PPV_ARGS(&color))))
        {
            UpscaleFail("the picture is not a 2D texture");
            return true;
        }
        D3D11_BOX box = {0, 0, 0, static_cast<UINT>(f.renderWidth), static_cast<UINT>(f.renderHeight), 1};
        b.ctx11->CopySubresourceRegion(u.color11.Get(), 0, 0, 0, 0, color.Get(), 0, &box);
        const bool rayMotion = g_upscaleRayMotion.load() != 0 && g_upscaleRayMotionFrames.load() > 0;
        const bool motion = f.motion != nullptr || rayMotion;
        if (f.motion && !rayMotion)
        {
            ComPtr<ID3D11Texture2D> mv;
            if (SUCCEEDED(static_cast<ID3D11Resource*>(f.motion)->QueryInterface(IID_PPV_ARGS(&mv))))
                b.ctx11->CopySubresourceRegion(u.motion11.Get(), 0, 0, 0, 0, mv.Get(), 0, &box);
        }
        const int debug = g_upscaleJitterFlip.load();
        // the HDR output's picture, when there is one of this frame's size (never a frame late: HdrOutput.cs)
        u.hdrNow = false;
        if (f.hdr && g_upscaleLate.load() == 0)
        {
            ComPtr<ID3D11Texture2D> hdr;
            D3D11_TEXTURE2D_DESC d = {};
            if (SUCCEEDED(static_cast<ID3D11Resource*>(f.hdr)->QueryInterface(IID_PPV_ARGS(&hdr))))
                hdr->GetDesc(&d);
            if (d.Width == static_cast<UINT>(f.renderWidth) && d.Height == static_cast<UINT>(f.renderHeight) && UpscaleEnsureHdr(b, backend))
            {
                b.ctx11->CopySubresourceRegion(u.hdrColor11.Get(), 0, 0, 0, 0, hdr.Get(), 0, &box);
                u.hdrNow = true;
            }
        }
        else if (u.hdrBackend != 0)
        {
            UpscaleIdle(b);
            UpscaleDropHdr();
        }
        if (g_upscaleLate.load() != 0 && u.pending)
            u.pending = false; // the ray tracing did not run since the last frame: this frame's upscale now, as without the delay
        else if (g_upscaleLate.load() != 0)
        {
            // a frame late: this frame's depth kept beside the picture; the upscale goes into the next ray tracing submission
            D3D11_BOX depthBox = {0, 0, 0, static_cast<UINT>(f.renderWidth), static_cast<UINT>(f.renderHeight), 1};
            b.ctx11->CopySubresourceRegion(u.depthIn11.Get(), 0, 0, 0, 0, b.depth11.Get(), 0, &depthBox);
            u.pending = true;
            u.pendingFrame = f;
            u.pendingBackend = backend;
            u.pendingDisplayWidth = displayWidth;
            u.pendingDisplayHeight = displayHeight;
            u.pendingMotion = motion;
            // the output the image effects draw now is the one the last ray tracing submission wrote: Unity waits for that one
            // even when it skips the trace's wait (overlap)
            if (u.lateFence != 0 && g_skipTraceWait.load())
                CHECK(b.ctx11->Wait(b.fence11.Get(), u.lateFence));
            return true;
        }
        const UINT64 copied = ++b.fenceValue;
        CHECK(b.ctx11->Signal(b.fence11.Get(), copied));
        if ((debug & 8) == 0)
            b.ctx11->Flush();
        CHECK(b.queue->Wait(b.fence12.Get(), copied));

        const UINT s = u.next;
        u.next = (u.next + 1) % FrameSlots;
        if (u.slotFence[s] > b.fenceValue)
        {
            // never signalled on this device: a value kept from an earlier one (a bug; UpscaleRelease forgets them)
            Log("super resolution: slot %u kept fence value %llu from an earlier device (this one is at %llu); forgotten", s,
                u.slotFence[s], b.fenceValue);
            u.slotFence[s] = 0;
        }
        if (u.slotFence[s] != 0 && !WaitForFence(b, u.slotFence[s]))
            return false;
        CHECK(u.allocators[s]->Reset());
        CHECK(u.list->Reset(u.allocators[s].Get(), nullptr));
        const bool ok = UpscaleRecord(b, u.list.Get(), f, backend, displayWidth, displayHeight, motion, b.depth12.Get(), debug);
        CHECK(u.list->Close());
        ID3D12CommandList* lists[] = {u.list.Get()};
        b.queue->ExecuteCommandLists(1, lists);
        const UINT64 done = ++b.fenceValue;
        CHECK(b.queue->Signal(b.fence12.Get(), done));
        u.slotFence[s] = done;
        CHECK(b.ctx11->Wait(b.fence11.Get(), done));
        if (!ok)
        {
            UpscaleFail(backend == 1 ? "ffxDispatch failed" : "DLSS evaluation failed (see Streamline's messages)");
            if (backend == 1)
                g_fsrBridgeFailed = 1;
            return true;
        }
        if (g_upscaleStatus.load() != 1 || u.runningBackend != backend)
            Log("super resolution: %s running (%dx%d -> %dx%d)", backend == 1 ? "FSR" : "DLSS", f.renderWidth, f.renderHeight, displayWidth, displayHeight);
        if (g_upscaleStatus.load() != 1 || u.runningBackend != backend)
            UpscaleRuns(backend);
        u.runningBackend = backend;
        g_upscaleStatus = 1;
        u.failure.clear();
        g_upscaleFrames_done++;
        return true;
    }
