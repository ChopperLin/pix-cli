// pix-cli deterministic D3D12 heap fixture (G3.8 oracle: heaps, placement, aliasing, tile mappings).
//
// Same frame every time; see README.md for the expected answers:
//   HeapFixtureBufferHeap (DEFAULT, 1 MiB, buffers only)
//     HeapFixtureAliasA   placed at      0, 65536 bytes
//     HeapFixtureAliasB   placed at      0, 131072 bytes   (aliases A)
//     HeapFixtureAliasC   placed at  65536, 65536 bytes    (aliases B's second half)
//     HeapFixturePlacedD  placed at 262144, 65536 bytes    (no alias)
//   HeapFixtureTileHeap (DEFAULT, 4 x 64 KiB tiles, non-RT textures only)
//   HeapFixtureReservedTex (reserved 256x256 RGBA8 = 2x2 tiles): tiles (0,0), (1,0) mapped to
//     heap tiles 0, 1 at startup; every frame maps (0,1) to heap tile 2 (UpdateTileMappings).
//   Frame: aliasing barrier A -> B, copy 256 bytes upload -> B, aliasing barrier B -> C,
//          copy 256 bytes upload -> C, Present.
//
// Usage: d3d12-heap-fixture.exe [--frames N] [--seconds S]  (or FIXTURE_FRAMES / FIXTURE_SECONDS)

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d12.h>
#include <dxgi1_6.h>
#include <wrl/client.h>

#include <chrono>
#include <cstdio>
#include <cstring>
#include <stdexcept>
#include <string>

using Microsoft::WRL::ComPtr;

namespace
{
constexpr UINT kSize = 64;
constexpr UINT64 kTile = D3D12_TILED_RESOURCE_TILE_SIZE_IN_BYTES; // 65536

void Check(HRESULT hr, const char* what)
{
    if (FAILED(hr))
    {
        char buf[256];
        std::snprintf(buf, sizeof(buf), "%s failed: 0x%08lX", what, static_cast<unsigned long>(hr));
        throw std::runtime_error(buf);
    }
}

void Name(ID3D12Object* obj, const wchar_t* name) { obj->SetName(name); }

D3D12_RESOURCE_DESC BufferDesc(UINT64 size)
{
    D3D12_RESOURCE_DESC d{};
    d.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
    d.Width = size;
    d.Height = 1;
    d.DepthOrArraySize = 1;
    d.MipLevels = 1;
    d.SampleDesc.Count = 1;
    d.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    return d;
}

D3D12_RESOURCE_BARRIER Aliasing(ID3D12Resource* before, ID3D12Resource* after)
{
    D3D12_RESOURCE_BARRIER b{};
    b.Type = D3D12_RESOURCE_BARRIER_TYPE_ALIASING;
    b.Aliasing.pResourceBefore = before;
    b.Aliasing.pResourceAfter = after;
    return b;
}

LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
{
    if (msg == WM_DESTROY)
    {
        PostQuitMessage(0);
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

class HeapFixture
{
public:
    explicit HeapFixture(HWND hwnd) { Init(hwnd); }
    ~HeapFixture() { WaitForGpu(); CloseHandle(fenceEvent_); }

    void RenderFrame()
    {
        // Tile (0,1) -> heap tile 2, on the queue, inside the captured frame.
        MapTile(0, 1, 2);

        Check(allocator_->Reset(), "allocator Reset");
        Check(list_->Reset(allocator_.Get(), nullptr), "list Reset");
        D3D12_RESOURCE_BARRIER ab = Aliasing(aliasA_.Get(), aliasB_.Get());
        list_->ResourceBarrier(1, &ab);
        list_->CopyBufferRegion(aliasB_.Get(), 0, upload_.Get(), 0, 256);
        D3D12_RESOURCE_BARRIER bc = Aliasing(aliasB_.Get(), aliasC_.Get());
        list_->ResourceBarrier(1, &bc);
        list_->CopyBufferRegion(aliasC_.Get(), 0, upload_.Get(), 0, 256);
        Check(list_->Close(), "list Close");
        ID3D12CommandList* lists[] = {list_.Get()};
        queue_->ExecuteCommandLists(1, lists);
        Check(swapChain_->Present(1, 0), "Present");
        WaitForGpu();
    }

private:
    void Init(HWND hwnd)
    {
        ComPtr<IDXGIFactory6> factory;
        Check(CreateDXGIFactory2(0, IID_PPV_ARGS(&factory)), "CreateDXGIFactory2");
        ComPtr<IDXGIAdapter1> adapter;
        Check(factory->EnumAdapterByGpuPreference(0, DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE, IID_PPV_ARGS(&adapter)), "EnumAdapterByGpuPreference");
        Check(D3D12CreateDevice(adapter.Get(), D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&device_)), "D3D12CreateDevice");
        Name(device_.Get(), L"HeapFixtureDevice");

        D3D12_FEATURE_DATA_D3D12_OPTIONS opts{};
        Check(device_->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS, &opts, sizeof(opts)), "CheckFeatureSupport");
        if (opts.TiledResourcesTier == D3D12_TILED_RESOURCES_TIER_NOT_SUPPORTED) throw std::runtime_error("tiled resources not supported");

        D3D12_COMMAND_QUEUE_DESC qd{};
        qd.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
        Check(device_->CreateCommandQueue(&qd, IID_PPV_ARGS(&queue_)), "CreateCommandQueue");
        Name(queue_.Get(), L"HeapFixtureQueue");

        DXGI_SWAP_CHAIN_DESC1 sd{};
        sd.Width = kSize;
        sd.Height = kSize;
        sd.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        sd.SampleDesc.Count = 1;
        sd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        sd.BufferCount = 2;
        sd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        ComPtr<IDXGISwapChain1> sc1;
        Check(factory->CreateSwapChainForHwnd(queue_.Get(), hwnd, &sd, nullptr, nullptr, &sc1), "CreateSwapChainForHwnd");
        Check(sc1.As(&swapChain_), "IDXGISwapChain3");

        Check(device_->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&allocator_)), "CreateCommandAllocator");
        Check(device_->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, allocator_.Get(), nullptr, IID_PPV_ARGS(&list_)), "CreateCommandList");
        Check(list_->Close(), "list Close");
        Check(device_->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&fence_)), "CreateFence");
        fenceEvent_ = CreateEventW(nullptr, FALSE, FALSE, nullptr);

        // Buffer heap with four placed buffers, three of them aliased.
        D3D12_HEAP_DESC hd{};
        hd.SizeInBytes = 1024 * 1024;
        hd.Properties.Type = D3D12_HEAP_TYPE_DEFAULT;
        hd.Alignment = D3D12_DEFAULT_RESOURCE_PLACEMENT_ALIGNMENT;
        hd.Flags = D3D12_HEAP_FLAG_ALLOW_ONLY_BUFFERS;
        Check(device_->CreateHeap(&hd, IID_PPV_ARGS(&bufferHeap_)), "buffer heap");
        Name(bufferHeap_.Get(), L"HeapFixtureBufferHeap");
        aliasA_ = Placed(0, kTile, L"HeapFixtureAliasA");
        aliasB_ = Placed(0, 2 * kTile, L"HeapFixtureAliasB");
        aliasC_ = Placed(kTile, kTile, L"HeapFixtureAliasC");
        placedD_ = Placed(4 * kTile, kTile, L"HeapFixturePlacedD");

        D3D12_HEAP_PROPERTIES up{};
        up.Type = D3D12_HEAP_TYPE_UPLOAD;
        auto ud = BufferDesc(kTile);
        Check(device_->CreateCommittedResource(&up, D3D12_HEAP_FLAG_NONE, &ud, D3D12_RESOURCE_STATE_GENERIC_READ, nullptr, IID_PPV_ARGS(&upload_)), "upload");
        Name(upload_.Get(), L"HeapFixtureUpload");
        void* mapped = nullptr;
        D3D12_RANGE none{0, 0};
        Check(upload_->Map(0, &none, &mapped), "Map");
        for (UINT i = 0; i < 64; ++i) static_cast<UINT*>(mapped)[i] = 0xA0000000u + i;
        upload_->Unmap(0, nullptr);

        // Tile heap and a reserved 256x256 RGBA8 texture (2x2 tiles of 128x128 texels).
        D3D12_HEAP_DESC td{};
        td.SizeInBytes = 4 * kTile;
        td.Properties.Type = D3D12_HEAP_TYPE_DEFAULT;
        td.Alignment = D3D12_DEFAULT_RESOURCE_PLACEMENT_ALIGNMENT;
        td.Flags = D3D12_HEAP_FLAG_DENY_BUFFERS | D3D12_HEAP_FLAG_DENY_RT_DS_TEXTURES;
        Check(device_->CreateHeap(&td, IID_PPV_ARGS(&tileHeap_)), "tile heap");
        Name(tileHeap_.Get(), L"HeapFixtureTileHeap");
        D3D12_RESOURCE_DESC rd{};
        rd.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        rd.Width = 256;
        rd.Height = 256;
        rd.DepthOrArraySize = 1;
        rd.MipLevels = 1;
        rd.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        rd.SampleDesc.Count = 1;
        rd.Layout = D3D12_TEXTURE_LAYOUT_64KB_UNDEFINED_SWIZZLE;
        Check(device_->CreateReservedResource(&rd, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&reserved_)), "reserved texture");
        Name(reserved_.Get(), L"HeapFixtureReservedTex");
        MapTile(0, 0, 0);
        MapTile(1, 0, 1);
        WaitForGpu();
    }

    ComPtr<ID3D12Resource> Placed(UINT64 offset, UINT64 size, const wchar_t* name)
    {
        ComPtr<ID3D12Resource> r;
        auto d = BufferDesc(size);
        Check(device_->CreatePlacedResource(bufferHeap_.Get(), offset, &d, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&r)), "placed buffer");
        Name(r.Get(), name);
        return r;
    }

    void MapTile(UINT x, UINT y, UINT heapTile)
    {
        D3D12_TILED_RESOURCE_COORDINATE c{x, y, 0, 0};
        D3D12_TILE_REGION_SIZE s{};
        s.NumTiles = 1;
        D3D12_TILE_RANGE_FLAGS flags = D3D12_TILE_RANGE_FLAG_NONE;
        UINT count = 1;
        queue_->UpdateTileMappings(reserved_.Get(), 1, &c, &s, tileHeap_.Get(), 1, &flags, &heapTile, &count, D3D12_TILE_MAPPING_FLAG_NONE);
    }

    void WaitForGpu()
    {
        if (!queue_ || !fence_) return;
        const UINT64 value = ++fenceValue_;
        Check(queue_->Signal(fence_.Get(), value), "Signal");
        if (fence_->GetCompletedValue() < value)
        {
            Check(fence_->SetEventOnCompletion(value, fenceEvent_), "SetEventOnCompletion");
            WaitForSingleObject(fenceEvent_, INFINITE);
        }
    }

    ComPtr<ID3D12Device> device_;
    ComPtr<ID3D12CommandQueue> queue_;
    ComPtr<IDXGISwapChain3> swapChain_;
    ComPtr<ID3D12CommandAllocator> allocator_;
    ComPtr<ID3D12GraphicsCommandList> list_;
    ComPtr<ID3D12Fence> fence_;
    ComPtr<ID3D12Heap> bufferHeap_, tileHeap_;
    ComPtr<ID3D12Resource> aliasA_, aliasB_, aliasC_, placedD_, upload_, reserved_;
    HANDLE fenceEvent_ = nullptr;
    UINT64 fenceValue_ = 0;
};
} // namespace

int wmain(int argc, wchar_t** argv)
{
    try
    {
        long long frames = 0;
        double seconds = 0;
        wchar_t buf[64];
        if (GetEnvironmentVariableW(L"FIXTURE_FRAMES", buf, 64) > 0) frames = _wtoll(buf);
        if (GetEnvironmentVariableW(L"FIXTURE_SECONDS", buf, 64) > 0) seconds = _wtof(buf);
        for (int i = 1; i < argc; ++i)
        {
            std::wstring a = argv[i];
            if (a == L"--frames" && i + 1 < argc) frames = _wtoll(argv[++i]);
            else if (a == L"--seconds" && i + 1 < argc) seconds = _wtof(argv[++i]);
            else throw std::runtime_error("unknown argument");
        }

        WNDCLASSEXW wc{sizeof(wc)};
        wc.lpfnWndProc = WndProc;
        wc.hInstance = GetModuleHandleW(nullptr);
        wc.lpszClassName = L"PixCliD3D12HeapFixture";
        RegisterClassExW(&wc);
        HWND hwnd = CreateWindowExW(0, wc.lpszClassName, L"pix-cli D3D12 heap fixture", WS_OVERLAPPEDWINDOW,
                                    CW_USEDEFAULT, CW_USEDEFAULT, 200, 200, nullptr, nullptr, wc.hInstance, nullptr);
        ShowWindow(hwnd, SW_SHOWNOACTIVATE);

        HeapFixture fixture(hwnd);
        auto start = std::chrono::steady_clock::now();
        long long frame = 0;
        MSG msg{};
        bool running = true;
        while (running)
        {
            while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE))
            {
                if (msg.message == WM_QUIT) running = false;
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
            if (!running) break;
            fixture.RenderFrame();
            ++frame;
            double elapsed = std::chrono::duration<double>(std::chrono::steady_clock::now() - start).count();
            if ((frames > 0 && frame >= frames) || (seconds > 0 && elapsed >= seconds)) break;
        }
        std::fprintf(stderr, "d3d12-heap-fixture: rendered %lld frames\n", frame);
        return 0;
    }
    catch (const std::exception& e)
    {
        std::fprintf(stderr, "d3d12-heap-fixture: %s\n", e.what());
        return 1;
    }
}
