// 输出层前提试验：父窗口 8 位 flip 交换链 + 被禁用的子窗口 HDR10 交换链，同一个 D3D11 设备；不抢焦点，约 4 秒后退出
#include <dxgi1_6.h>
#include <d3d11.h>
#include <cstdio>
#include <cmath>
#pragma comment(lib,"dxgi")
#pragma comment(lib,"d3d11")
#pragma comment(lib,"user32")
static double PQ(double n){ double y=pow(n/10000,2610./16384); return pow((3424./4096+2413./128*y)/(1+2392./128*y),2523./32); }
static void Pump(){ MSG m; while(PeekMessageW(&m,0,0,0,PM_REMOVE)) DispatchMessageW(&m); }
#define H(x) do{ HRESULT r=(x); printf("%-62s 0x%08lx\n",#x,r);}while(0)
int main(){ SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
 WNDCLASSW c={}; c.lpfnWndProc=DefWindowProcW; c.hInstance=GetModuleHandleW(0); c.lpszClassName=L"layertest"; RegisterClassW(&c);
 int sx=GetSystemMetrics(SM_CXSCREEN),sy=GetSystemMetrics(SM_CYSCREEN);
 HWND p=CreateWindowExW(WS_EX_NOACTIVATE|WS_EX_TOPMOST|WS_EX_TOOLWINDOW,c.lpszClassName,L"",WS_POPUP,sx-400,sy-320,320,180,0,0,c.hInstance,0);
 HWND k=CreateWindowExW(WS_EX_NOPARENTNOTIFY,c.lpszClassName,L"",WS_CHILD|WS_VISIBLE|WS_DISABLED,0,0,320,180,p,0,c.hInstance,0);
 HWND before=GetForegroundWindow(); ShowWindow(p,SW_SHOWNOACTIVATE); Pump();
 ID3D11Device* v; ID3D11DeviceContext* x; D3D11CreateDevice(0,D3D_DRIVER_TYPE_HARDWARE,0,0,0,0,D3D11_SDK_VERSION,&v,0,&x);
 IDXGIDevice1* dd; v->QueryInterface(&dd); IDXGIAdapter* a; dd->GetAdapter(&a); IDXGIFactory2* f; a->GetParent(__uuidof(IDXGIFactory2),(void**)&f);
 DXGI_SWAP_CHAIN_DESC1 d={}; d.Width=320; d.Height=180; d.Format=DXGI_FORMAT_R8G8B8A8_UNORM; d.SampleDesc.Count=1; d.BufferUsage=DXGI_USAGE_RENDER_TARGET_OUTPUT; d.BufferCount=2; d.SwapEffect=DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;
 IDXGISwapChain1 *sp=0,*sk1=0; H(f->CreateSwapChainForHwnd(v,p,&d,0,0,&sp));
 d.Format=DXGI_FORMAT_R10G10B10A2_UNORM; d.SwapEffect=DXGI_SWAP_EFFECT_FLIP_DISCARD; d.Flags=DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING; H(f->CreateSwapChainForHwnd(v,k,&d,0,0,&sk1)); if(!sp||!sk1) return 1;
 IDXGISwapChain4* sk; H(sk1->QueryInterface(&sk)); UINT s=0; sk->CheckColorSpaceSupport(DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020,&s); printf("子窗口 HDR10 支持标志 %u\n",s); H(sk->SetColorSpace1(DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020));
 DXGI_HDR_METADATA_HDR10 m={}; m.RedPrimary[0]=33850;m.RedPrimary[1]=16050;m.GreenPrimary[0]=12450;m.GreenPrimary[1]=34250;m.BluePrimary[0]=7300;m.BluePrimary[1]=2850;m.WhitePoint[0]=15635;m.WhitePoint[1]=16450;m.MaxMasteringLuminance=1200;m.MinMasteringLuminance=0;m.MaxContentLightLevel=1200;m.MaxFrameAverageLightLevel=265;
 H(sk->SetHDRMetaData(DXGI_HDR_METADATA_TYPE_HDR10,sizeof m,&m)); f->MakeWindowAssociation(p,DXGI_MWA_NO_ALT_ENTER);
 LARGE_INTEGER q,t0,t1; QueryPerformanceFrequency(&q); double worst=0,sum=0; int n=0;
 for(int i=0;i<480;i++){ Pump(); QueryPerformanceCounter(&t0); ID3D11Texture2D* b; ID3D11RenderTargetView* r; 
  sp->GetBuffer(0,__uuidof(*b),(void**)&b); v->CreateRenderTargetView(b,0,&r); float g[4]={.2f,.2f,.2f,1}; x->ClearRenderTargetView(r,g); r->Release(); b->Release();
  sk->GetBuffer(0,__uuidof(*b),(void**)&b); v->CreateRenderTargetView(b,0,&r); float e=(float)PQ(i%240<120?203:600); float w[4]={e,e,e,1}; x->ClearRenderTargetView(r,w);
  if(i==200){ D3D11_TEXTURE2D_DESC td; b->GetDesc(&td); td.Usage=D3D11_USAGE_STAGING; td.BindFlags=0; td.CPUAccessFlags=D3D11_CPU_ACCESS_READ; td.MiscFlags=0; ID3D11Texture2D* st; v->CreateTexture2D(&td,0,&st); x->CopyResource(st,b); D3D11_MAPPED_SUBRESOURCE mm; x->Map(st,0,D3D11_MAP_READ,0,&mm); printf("600 尼特读回码值 %u，理论 %.1f\n",*(UINT*)mm.pData&1023,PQ(600)*1023); x->Unmap(st,0); st->Release(); }
  r->Release(); b->Release(); sk->Present(0,DXGI_PRESENT_ALLOW_TEARING); QueryPerformanceCounter(&t1); double ms=(t1.QuadPart-t0.QuadPart)*1000./q.QuadPart; if(i>20){sum+=ms;n++; if(ms>worst)worst=ms;} sp->Present(1,0);
  if(i==240){ RECT pr; GetWindowRect(p,&pr); POINT pt={pr.left+160,pr.top+90}; HWND hit=WindowFromPoint(pt); printf("鼠标命中：%s\n",hit==p?"父窗口（穿透成立）":hit==k?"子窗口（没穿透）":"别的窗口"); printf("前台窗口没变：%d，子窗口拿到焦点：%d\n",before==GetForegroundWindow(),GetFocus()==k); DXGI_FRAME_STATISTICS fs; H(sk->GetFrameStatistics(&fs));
   SetWindowPos(p,0,sx-480,sy-400,400,225,SWP_NOACTIVATE|SWP_NOZORDER); SetWindowPos(k,0,0,0,400,225,SWP_NOACTIVATE|SWP_NOZORDER); x->ClearState(); H(sk->ResizeBuffers(0,400,225,DXGI_FORMAT_UNKNOWN,DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING)); H(sp->ResizeBuffers(0,400,225,DXGI_FORMAT_UNKNOWN,0)); RECT kr; GetWindowRect(k,&kr); GetWindowRect(p,&pr); printf("移动缩放后子窗口与父窗口重合：%d\n",EqualRect(&kr,&pr)); }
  if(i==360){ HRESULT h1=sk->Present(0,DXGI_PRESENT_TEST); ShowWindow(k,SW_HIDE); printf("隐藏输出层后父窗口照常：可见 %d，测试呈现 0x%08lx\n",IsWindowVisible(p),h1); } }
 printf("子层每帧 CPU 平均 %.3f ms，最长 %.3f ms\n",sum/n,worst); return 0; }
