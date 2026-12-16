// 全屏实测：只有游戏那样的窗口，和上面再盖一层 HDR10 输出层，各跑几秒。问系统两件事：
//   画面走哪条路（直通 / 硬件叠加 / 桌面合成）：直通或叠加才可能有可变刷新率和最低延迟
//   从呈现到上屏要多久
// 会全屏占用主显示器约 25 秒，按 Esc 退出。编译见文件末尾
#include <dxgi1_6.h>
#include <d3d11.h>
#include <algorithm>
#include <cstdio>
#include <map>
#include <vector>
#pragma comment(lib, "dxgi")
#pragma comment(lib, "d3d11")
#pragma comment(lib, "user32")

static double Ms(LONGLONG t) { static LARGE_INTEGER f; if (!f.QuadPart) QueryPerformanceFrequency(&f); return t * 1000.0 / f.QuadPart; }
static LONGLONG Now() { LARGE_INTEGER t; QueryPerformanceCounter(&t); return t.QuadPart; }
static bool quit = false;
static LRESULT CALLBACK Proc(HWND w, UINT m, WPARAM a, LPARAM b)
{
    if (m == WM_KEYDOWN && a == VK_ESCAPE) quit = true;
    if (m == WM_ERASEBKGND) return 1;
    return DefWindowProcW(w, m, a, b);
}
static void Pump() { MSG m; while (PeekMessageW(&m, nullptr, 0, 0, PM_REMOVE)) { TranslateMessage(&m); DispatchMessageW(&m); } }

struct Chain
{
    IDXGISwapChain1* swap = nullptr; IDXGISwapChainMedia* media = nullptr;
    std::map<UINT, LONGLONG> sent; std::vector<double> delay; std::map<int, int> modes; UINT last = 0;
    void Presented() { UINT n = 0; swap->GetLastPresentCount(&n); sent[n] = Now(); }
    void Look()
    {
        DXGI_FRAME_STATISTICS_MEDIA s = {};
        if (!media || FAILED(media->GetFrameStatisticsMedia(&s)) || s.PresentCount == last) return;
        last = s.PresentCount; modes[s.CompositionMode]++;
        auto it = sent.find(s.PresentCount);
        if (it != sent.end() && s.SyncQPCTime.QuadPart > it->second) delay.push_back(Ms(s.SyncQPCTime.QuadPart - it->second));
        sent.erase(sent.begin(), sent.lower_bound(s.PresentCount));
    }
    void Print(const char* name)
    {
        const char* what[] = {"桌面合成", "硬件叠加", "直通", "合成失败"}; // DXGI_FRAME_PRESENTATION_MODE (dxgi1_3.h)
        printf("    %s：", name);
        for (auto& m : modes) printf("%s %d 次  ", m.first >= 0 && m.first <= 3 ? what[m.first] : "?", m.second);
        std::sort(delay.begin(), delay.end());
        if (!delay.empty()) printf("| 呈现到上屏 中位 %.2f ms，99%% %.2f", delay[delay.size() / 2], delay[delay.size() * 99 / 100]);
        puts("");
    }
};

static void Run(const char* name, bool layer, double workMs, UINT sync)
{
    HINSTANCE h = GetModuleHandleW(nullptr);
    const int cx = GetSystemMetrics(SM_CXSCREEN), cy = GetSystemMetrics(SM_CYSCREEN);
    HWND p = CreateWindowExW(0, L"hdrlayerfull", L"HDR 输出层全屏实测", WS_POPUP | WS_VISIBLE, 0, 0, cx, cy, nullptr, nullptr, h, nullptr);
    HWND k = layer ? CreateWindowExW(WS_EX_NOPARENTNOTIFY, L"hdrlayerfull", L"", WS_CHILD | WS_VISIBLE | WS_DISABLED, 0, 0, cx, cy, p, nullptr, h, nullptr) : nullptr;
    SetForegroundWindow(p); Pump();
    ID3D11Device* v; ID3D11DeviceContext* x; D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &v, nullptr, &x);
    IDXGIDevice1* dd; v->QueryInterface(&dd); IDXGIAdapter* ad; dd->GetAdapter(&ad); IDXGIFactory2* f; ad->GetParent(__uuidof(IDXGIFactory2), (void**)&f);
    DXGI_SWAP_CHAIN_DESC1 d = {}; d.Width = cx; d.Height = cy; d.Format = DXGI_FORMAT_R8G8B8A8_UNORM; d.SampleDesc.Count = 1; d.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT; d.BufferCount = 2;
    d.SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL; d.Flags = DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING; // 和 Unity 的交换链一样
    Chain a, b; f->CreateSwapChainForHwnd(v, p, &d, nullptr, nullptr, &a.swap); a.swap->QueryInterface(&a.media);
    if (layer)
    {
        d.Format = DXGI_FORMAT_R10G10B10A2_UNORM; d.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD; d.Flags = 0; f->CreateSwapChainForHwnd(v, k, &d, nullptr, nullptr, &b.swap); b.swap->QueryInterface(&b.media);
        IDXGISwapChain3* s3; b.swap->QueryInterface(&s3); s3->SetColorSpace1(DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020); s3->Release();
    }
    auto clear = [&](IDXGISwapChain1* s, float g) { ID3D11Texture2D* t; ID3D11RenderTargetView* r; s->GetBuffer(0, __uuidof(*t), (void**)&t); v->CreateRenderTargetView(t, nullptr, &r); float c[4] = {g, g, g, 1}; x->ClearRenderTargetView(r, c); r->Release(); t->Release(); };
    std::vector<double> frames; LONGLONG last = Now(), start = last; int i = 0;
    while (Ms(Now() - start) < 5000 && !quit)
    {
        Pump(); LONGLONG w = Now(); while (Ms(Now() - w) < workMs) {}
        const float g = 0.2f + 0.1f * ((i++ / 30) & 1); clear(a.swap, g);
        if (layer) { clear(b.swap, 0.3f + 0.1f * ((i / 30) & 1)); b.swap->Present(0, 0); b.Presented(); b.Look(); }
        a.swap->Present(sync, 0); a.Presented(); a.Look();
        LONGLONG n = Now(); if (Ms(n - start) > 1000) frames.push_back(Ms(n - last)); last = n;
    }
    std::sort(frames.begin(), frames.end());
    if (!frames.empty()) printf("  %s：帧间隔 中位 %.2f ms，99%% %.2f\n", name, frames[frames.size() / 2], frames[frames.size() * 99 / 100]);
    a.Print("游戏自己的画面"); if (layer) b.Print("HDR 输出层");
    x->ClearState(); if (b.media) b.media->Release(); if (b.swap) b.swap->Release(); if (a.media) a.media->Release(); a.swap->Release(); x->Flush(); x->Release(); v->Release(); DestroyWindow(p); Pump();
}

int main()
{
    SetConsoleOutputCP(65001); SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    WNDCLASSW c = {}; c.lpfnWndProc = Proc; c.hInstance = GetModuleHandleW(nullptr); c.lpszClassName = L"hdrlayerfull"; c.hCursor = LoadCursor(nullptr, IDC_ARROW); RegisterClassW(&c);
    puts("每帧 18 ms 的负载（约 55 帧）");
    Run("没有输出层，垂直同步开", false, 18, 1); if (!quit) Run("有输出层，垂直同步开", true, 18, 1);
    if (!quit) Run("没有输出层，垂直同步关", false, 18, 0); if (!quit) Run("有输出层，垂直同步关", true, 18, 0);
    return 0;
}
// cl /nologo /utf-8 /EHsc /O2 /std:c++17 output_layer_fullscreen.cpp
