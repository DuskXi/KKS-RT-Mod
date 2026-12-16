// 2026-12-12: holds video memory on the card, so a game beside it runs out of it (a studio hang seen once, with the game 4.8 GB
// over its budget). Buffers at the highest residency priority, all of them used 10 times a second, so Windows moves the game's
// memory out and not these. Lets go at once when its standard input closes (the script that started it ended) or the time is over.
//   vram_hold.exe <MB> <seconds>
#include <windows.h>
#include <d3d12.h>
#include <dxgi1_6.h>
#include <wrl/client.h>
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <thread>
#include <vector>
using Microsoft::WRL::ComPtr;

#define CHECK(x) do { const HRESULT hr = (x); if (FAILED(hr)) { printf("failed 0x%08lX: %s\n", static_cast<unsigned long>(hr), #x); fflush(stdout); return 1; } } while (0)

int main(int argc, char** argv)
{
    const UINT64 wantMb = argc > 1 ? strtoull(argv[1], nullptr, 10) : 1024;
    const double seconds = argc > 2 ? atof(argv[2]) : 60.0;
    ComPtr<IDXGIFactory6> factory;
    ComPtr<IDXGIAdapter3> adapter;
    CHECK(CreateDXGIFactory2(0, IID_PPV_ARGS(&factory)));
    CHECK(factory->EnumAdapterByGpuPreference(0, DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE, IID_PPV_ARGS(&adapter)));
    ComPtr<ID3D12Device1> device;
    CHECK(D3D12CreateDevice(adapter.Get(), D3D_FEATURE_LEVEL_12_0, IID_PPV_ARGS(&device)));
    ComPtr<ID3D12CommandQueue> queue;
    D3D12_COMMAND_QUEUE_DESC qd = {};
    qd.Type = D3D12_COMMAND_LIST_TYPE_COPY;
    CHECK(device->CreateCommandQueue(&qd, IID_PPV_ARGS(&queue)));
    ComPtr<ID3D12CommandAllocator> allocator;
    ComPtr<ID3D12GraphicsCommandList> list;
    CHECK(device->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_COPY, IID_PPV_ARGS(&allocator)));
    CHECK(device->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_COPY, allocator.Get(), nullptr, IID_PPV_ARGS(&list)));
    list->Close();
    ComPtr<ID3D12Fence> fence;
    CHECK(device->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&fence)));
    HANDLE reached = CreateEventW(nullptr, FALSE, FALSE, nullptr);

    std::atomic<bool> stop{false};
    std::thread([&] { while (fgetc(stdin) != EOF) {} stop = true; }).detach();

    const UINT64 block = 256ull << 20;
    std::vector<ComPtr<ID3D12Resource>> held;
    UINT64 value = 0;
    const ULONGLONG start = GetTickCount64();
    ULONGLONG said = 0;
    while (!stop && GetTickCount64() - start < static_cast<ULONGLONG>(seconds * 1000.0))
    {
        if ((held.size() + 1) * 256 <= wantMb)
        {
            D3D12_HEAP_PROPERTIES heap = {};
            heap.Type = D3D12_HEAP_TYPE_DEFAULT;
            D3D12_RESOURCE_DESC d = {};
            d.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
            d.Width = block;
            d.Height = d.DepthOrArraySize = d.MipLevels = 1;
            d.SampleDesc.Count = 1;
            d.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
            ComPtr<ID3D12Resource> r;
            const HRESULT hr = device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &d, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&r));
            if (FAILED(hr))
            {
                printf("no more after %zu MB (0x%08lX)\n", held.size() * 256, static_cast<unsigned long>(hr));
                return 1;
            }
            ID3D12Pageable* p = r.Get();
            D3D12_RESIDENCY_PRIORITY high = D3D12_RESIDENCY_PRIORITY_MAXIMUM;
            device->SetResidencyPriority(1, &p, &high);
            held.push_back(r);
        }
        if (held.size() > 1)
        {
            CHECK(allocator->Reset());
            CHECK(list->Reset(allocator.Get(), nullptr));
            for (size_t i = 1; i < held.size(); i++)
                list->CopyBufferRegion(held[i].Get(), 0, held[0].Get(), i * 256, 256);
            CHECK(list->Close());
            ID3D12CommandList* lists[] = {list.Get()};
            queue->ExecuteCommandLists(1, lists);
            CHECK(queue->Signal(fence.Get(), ++value));
            CHECK(fence->SetEventOnCompletion(value, reached));
            WaitForSingleObject(reached, 20000);
            CHECK(device->GetDeviceRemovedReason());
        }
        if (GetTickCount64() - said > 10000)
        {
            said = GetTickCount64();
            DXGI_QUERY_VIDEO_MEMORY_INFO info = {};
            adapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &info);
            printf("%.0f s: holds %zu MB, %llu MB of it on the card, budget %llu MB\n", (GetTickCount64() - start) / 1000.0, held.size() * 256,
                   static_cast<unsigned long long>(info.CurrentUsage >> 20), static_cast<unsigned long long>(info.Budget >> 20));
            fflush(stdout);
        }
        Sleep(held.size() * 256 + 256 <= wantMb ? 20 : 100);
    }
    printf("let go of %zu MB after %.0f s\n", held.size() * 256, (GetTickCount64() - start) / 1000.0);
    return 0;
}
