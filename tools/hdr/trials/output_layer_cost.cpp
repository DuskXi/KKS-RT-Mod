// 拆开量：子层的等待花在哪、几个缓冲才不等、有没有拖慢父窗口的帧率；不抢焦点
#include <dxgi1_6.h>
#include <d3d11.h>
#include <cstdio>
#include <vector>
#include <algorithm>
#pragma comment(lib,"dxgi")
#pragma comment(lib,"d3d11")
#pragma comment(lib,"user32")
static void Pump(){ MSG m; while(PeekMessageW(&m,0,0,0,PM_REMOVE)) DispatchMessageW(&m); }
static double Now(){ LARGE_INTEGER a,q; QueryPerformanceFrequency(&q); QueryPerformanceCounter(&a); return a.QuadPart*1000./q.QuadPart; }
static double P(std::vector<double> v,double p){ if(v.empty())return 0; std::sort(v.begin(),v.end()); return v[(size_t)(p*(v.size()-1))]; }
static void Clear(ID3D11Device*v,ID3D11DeviceContext*x,IDXGISwapChain1*s,float e){ ID3D11Texture2D*b; ID3D11RenderTargetView*r; s->GetBuffer(0,__uuidof(*b),(void**)&b); v->CreateRenderTargetView(b,0,&r); float c[4]={e,e,e,1}; x->ClearRenderTargetView(r,c); r->Release(); b->Release(); }
static bool stole=false;
static void Run(const char*name,bool layer,int buffers,UINT flags,UINT parentSync,double workMs){
 WNDCLASSW c={}; c.lpfnWndProc=DefWindowProcW; c.hInstance=GetModuleHandleW(0); c.lpszClassName=L"layertest2"; RegisterClassW(&c); int sx=GetSystemMetrics(SM_CXSCREEN),sy=GetSystemMetrics(SM_CYSCREEN);
 HWND p=CreateWindowExW(WS_EX_NOACTIVATE|WS_EX_TOPMOST|WS_EX_TOOLWINDOW,c.lpszClassName,L"",WS_POPUP,sx-400,sy-320,320,180,0,0,c.hInstance,0); HWND k=layer?CreateWindowExW(WS_EX_NOPARENTNOTIFY,c.lpszClassName,L"",WS_CHILD|WS_VISIBLE|WS_DISABLED,0,0,320,180,p,0,c.hInstance,0):0; ShowWindow(p,SW_SHOWNOACTIVATE); Pump();
 ID3D11Device*v; ID3D11DeviceContext*x; D3D11CreateDevice(0,D3D_DRIVER_TYPE_HARDWARE,0,0,0,0,D3D11_SDK_VERSION,&v,0,&x); IDXGIDevice1*dd; v->QueryInterface(&dd); IDXGIAdapter*a; dd->GetAdapter(&a); IDXGIFactory2*f; a->GetParent(__uuidof(IDXGIFactory2),(void**)&f);
 DXGI_SWAP_CHAIN_DESC1 d={}; d.Width=320; d.Height=180; d.Format=DXGI_FORMAT_R8G8B8A8_UNORM; d.SampleDesc.Count=1; d.BufferUsage=DXGI_USAGE_RENDER_TARGET_OUTPUT; d.BufferCount=2; d.SwapEffect=DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL; IDXGISwapChain1*sp=0,*sk=0; f->CreateSwapChainForHwnd(v,p,&d,0,0,&sp);
 if(layer){ d.Format=DXGI_FORMAT_R10G10B10A2_UNORM; d.BufferCount=buffers; d.SwapEffect=DXGI_SWAP_EFFECT_FLIP_DISCARD; f->CreateSwapChainForHwnd(v,k,&d,0,0,&sk); IDXGISwapChain3*s3; sk->QueryInterface(&s3); s3->SetColorSpace1(DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020); s3->Release(); }
 std::vector<double> draw,pres,par,frame; int busy=0; double last=Now();
 for(int i=0;i<400;i++){ Pump(); double w=Now(); while(Now()-w<workMs); Clear(v,x,sp,.2f); double t0=Now(),t1=t0,t2=t0; if(layer){ Clear(v,x,sk,.58f); t1=Now(); if(sk->Present(0,flags)==DXGI_ERROR_WAS_STILL_DRAWING) busy++; t2=Now(); } sp->Present(parentSync,0); double t3=Now(); if(i>60){ draw.push_back(t1-t0); pres.push_back(t2-t1); par.push_back(t3-t2); frame.push_back(t3-last);} last=t3; if(GetForegroundWindow()==p) stole=true; }
 double avg=0; for(double q:frame) avg+=q; avg/=frame.size();
 printf("%-34s 一帧 %.2f ms（中位 %.2f，99%% %.2f）| 子层画 %.2f 呈现 %.2f | 父层呈现 %.2f | 跳过 %d\n",name,avg,P(frame,.5),P(frame,.99),P(draw,.5),P(pres,.5),P(par,.5),busy);
 x->ClearState(); if(sk) sk->Release(); sp->Release(); x->Flush(); x->Release(); v->Release(); DestroyWindow(p); Pump(); }
int main(){ SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
 for(double w:{1.0,10.0}){ printf("每帧模拟工作 %.0f ms\n",w); for(UINT s:{1u,0u}){ const char*t=s?"垂直同步开":"垂直同步关"; printf(" %s\n",t);
  Run("  没有输出层",false,0,0,s,w); Run("  输出层 2 缓冲",true,2,0,s,w); Run("  输出层 3 缓冲",true,3,0,s,w); Run("  输出层 3 缓冲 不等待",true,3,DXGI_PRESENT_DO_NOT_WAIT,s,w); } }
 printf("试验窗口当过前台窗口：%d\n",stole); }
