// pix-cli timing-memory fixture (batch P): deterministic page faults, PIX custom-allocator events and
// D3D12 residency operations for PIX timing captures. See README.md for the exact per-round script.
//
// Usage: timing-memory-fixture.exe <mode> [--seconds S] [--interval-ms N] [--out DIR] [--adapter I]
//                                         [--pressure-mb M]
//   modes: caps        list adapters with their local / non-local budgets, then exit
//          pagefaults  page-fault rounds (demand-zero, guard-page, transition, copy-on-write regions)
//          pixalloc    PIXRecordMemoryAllocationEvent / PIXRecordMemoryFreeEvent rounds (allocators 1, 100)
//          residency   Evict / MakeResident / EnqueueMakeResident / SetResidencyPriority rounds on 8 objects
//          pressure    residency over the adapter's local budget (demotions / migrations), see README
// Every round is one PIX CPU event "Round" (a nested event per step) on the thread "FixtureMain".
// The log <out>/timing-memory-<mode>.log lists every round's addresses and results.

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d12.h>
#include <dxgi1_6.h>
#include <wrl/client.h>

#include <chrono>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <stdexcept>
#include <string>
#include <thread>
#include <vector>

#define USE_PIX 1
#include <pix3.h>

using Microsoft::WRL::ComPtr;

namespace
{
constexpr SIZE_T kPage = 4096;
// Page-fault regions per round (pages).
constexpr SIZE_T kDemandZeroPages = 256;
constexpr SIZE_T kGuardPages = 32;
constexpr SIZE_T kTransitionPages = 128;
constexpr SIZE_T kCopyOnWritePages = 64;
// PIX custom allocators: id, allocations per round, size step; frees: every other allocation (id 1),
// all allocations (id 100).
constexpr USHORT kAllocA = 1;
constexpr int kAllocACount = 16;
constexpr USHORT kAllocB = 100;
constexpr int kAllocBCount = 4;
constexpr SIZE_T kAllocBSize = 4096;
// Residency objects.
constexpr int kBuffers = 6;
constexpr int kHeaps = 2;
constexpr UINT64 kObjectBytes = 4ull << 20;

FILE* g_log = nullptr;

void Log(const char* fmt, ...)
{
    va_list ap;
    va_start(ap, fmt);
    std::vprintf(fmt, ap);
    va_end(ap);
    if (g_log)
    {
        va_start(ap, fmt);
        std::vfprintf(g_log, fmt, ap);
        va_end(ap);
        std::fflush(g_log);
    }
}

void Check(HRESULT hr, const char* what)
{
    if (FAILED(hr))
    {
        char buf[256];
        std::snprintf(buf, sizeof(buf), "%s failed: 0x%08lX", what, static_cast<unsigned long>(hr));
        throw std::runtime_error(buf);
    }
}

void* Commit(SIZE_T pages, DWORD protect)
{
    void* p = VirtualAlloc(nullptr, pages * kPage, MEM_RESERVE | MEM_COMMIT, protect);
    if (!p) throw std::runtime_error("VirtualAlloc failed");
    return p;
}

// ---- page faults -----------------------------------------------------------------------------------

int TouchGuardPages(volatile uint8_t* p, SIZE_T pages)
{
    int hits = 0;
    for (SIZE_T i = 0; i < pages; ++i)
    {
        __try
        {
            (void)p[i * kPage];
        }
        __except (GetExceptionCode() == STATUS_GUARD_PAGE_VIOLATION ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH)
        {
            ++hits;
        }
        (void)p[i * kPage]; // the guard is gone: this touch must not fault again (page already present)
    }
    return hits;
}

void PageFaultRound(unsigned round)
{
    PIXBeginEvent(PIX_COLOR_INDEX(1), "Round");

    PIXBeginEvent(PIX_COLOR_INDEX(2), "DemandZero");
    auto* dz = static_cast<volatile uint8_t*>(Commit(kDemandZeroPages, PAGE_READWRITE));
    for (SIZE_T i = 0; i < kDemandZeroPages; ++i) dz[i * kPage] = static_cast<uint8_t>(i);
    PIXEndEvent();

    PIXBeginEvent(PIX_COLOR_INDEX(3), "GuardPage");
    auto* gp = static_cast<volatile uint8_t*>(Commit(kGuardPages, PAGE_READWRITE));
    for (SIZE_T i = 0; i < kGuardPages; ++i) gp[i * kPage] = 1; // materialise the pages first
    DWORD old = 0;
    if (!VirtualProtect(const_cast<uint8_t*>(gp), kGuardPages * kPage, PAGE_READWRITE | PAGE_GUARD, &old))
        throw std::runtime_error("VirtualProtect(PAGE_GUARD) failed");
    int guardHits = TouchGuardPages(gp, kGuardPages);
    PIXEndEvent();

    PIXBeginEvent(PIX_COLOR_INDEX(4), "Transition");
    auto* tr = static_cast<volatile uint8_t*>(Commit(kTransitionPages, PAGE_READWRITE));
    for (SIZE_T i = 0; i < kTransitionPages; ++i) tr[i * kPage] = 2;
    // VirtualUnlock on pages that are not locked removes them from the working set (they stay on the
    // modified / standby list), so the next touch is a soft transition fault. It reports ERROR_NOT_LOCKED.
    VirtualUnlock(const_cast<uint8_t*>(tr), kTransitionPages * kPage);
    for (SIZE_T i = 0; i < kTransitionPages; ++i) (void)tr[i * kPage];
    PIXEndEvent();

    PIXBeginEvent(PIX_COLOR_INDEX(5), "CopyOnWrite");
    HANDLE section = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, static_cast<DWORD>(kCopyOnWritePages * kPage), nullptr);
    if (!section) throw std::runtime_error("CreateFileMapping failed");
    auto* shared = static_cast<volatile uint8_t*>(MapViewOfFile(section, FILE_MAP_WRITE, 0, 0, kCopyOnWritePages * kPage));
    for (SIZE_T i = 0; i < kCopyOnWritePages; ++i) shared[i * kPage] = 3; // materialise the section pages
    auto* cow = static_cast<volatile uint8_t*>(MapViewOfFile(section, FILE_MAP_COPY, 0, 0, kCopyOnWritePages * kPage));
    if (!shared || !cow) throw std::runtime_error("MapViewOfFile failed");
    for (SIZE_T i = 0; i < kCopyOnWritePages; ++i) (void)cow[i * kPage];      // map the shared page into the view
    for (SIZE_T i = 0; i < kCopyOnWritePages; ++i) cow[i * kPage] = 4;        // first write: private copy
    PIXEndEvent();

    Log("round %u pagefaults demandZero=0x%p/%zu guard=0x%p/%zu guardHits=%d transition=0x%p/%zu shared=0x%p/%zu copyOnWrite=0x%p/%zu\n",
        round, (void*)dz, kDemandZeroPages, (void*)gp, kGuardPages, guardHits, (void*)tr, kTransitionPages, (void*)shared, kCopyOnWritePages, (void*)cow, kCopyOnWritePages);

    UnmapViewOfFile(const_cast<uint8_t*>(cow));
    UnmapViewOfFile(const_cast<uint8_t*>(shared));
    CloseHandle(section);
    VirtualFree(const_cast<uint8_t*>(dz), 0, MEM_RELEASE);
    VirtualFree(const_cast<uint8_t*>(gp), 0, MEM_RELEASE);
    VirtualFree(const_cast<uint8_t*>(tr), 0, MEM_RELEASE);
    PIXEndEvent();
}

// ---- PIX custom allocator events -------------------------------------------------------------------

// Synthetic, deterministic addresses: nothing is allocated, PIX records what it is told.
void* FakeBase(USHORT allocator, unsigned round, int i)
{
    return reinterpret_cast<void*>(0x00005A0000000000ull + (static_cast<uint64_t>(allocator) << 32) + (static_cast<uint64_t>(round) << 20) + static_cast<uint64_t>(i) * 0x1000);
}

SIZE_T SizeA(int i) { return static_cast<SIZE_T>(64 * (i + 1)); }
UINT64 Meta(unsigned round, int i) { return (static_cast<UINT64>(round) << 16) | static_cast<UINT64>(i); }

void PixAllocRound(unsigned round)
{
    PIXBeginEvent(PIX_COLOR_INDEX(1), "Round");
    PIXBeginEvent(PIX_COLOR_INDEX(2), "Alloc");
    for (int i = 0; i < kAllocACount; ++i) PIXRecordMemoryAllocationEvent(kAllocA, FakeBase(kAllocA, round, i), SizeA(i), Meta(round, i));
    for (int i = 0; i < kAllocBCount; ++i) PIXRecordMemoryAllocationEvent(kAllocB, FakeBase(kAllocB, round, i), kAllocBSize, Meta(round, i));
    PIXEndEvent();
    PIXBeginEvent(PIX_COLOR_INDEX(3), "Free");
    for (int i = 0; i < kAllocACount; i += 2) PIXRecordMemoryFreeEvent(kAllocA, FakeBase(kAllocA, round, i), SizeA(i), Meta(round, i));
    for (int i = 0; i < kAllocBCount; ++i) PIXRecordMemoryFreeEvent(kAllocB, FakeBase(kAllocB, round, i), kAllocBSize, Meta(round, i));
    PIXEndEvent();
    PIXEndEvent();
    Log("round %u pixalloc allocator%u base0=0x%p allocs=%d frees=%d allocator%u base0=0x%p allocs=%d frees=%d\n",
        round, kAllocA, FakeBase(kAllocA, round, 0), kAllocACount, kAllocACount / 2, kAllocB, FakeBase(kAllocB, round, 0), kAllocBCount, kAllocBCount);
}

// ---- D3D12 residency -------------------------------------------------------------------------------

struct Gpu
{
    ComPtr<IDXGIAdapter3> adapter;
    ComPtr<ID3D12Device3> device;
    ComPtr<ID3D12CommandQueue> queue;
    ComPtr<ID3D12Fence> fence;
    UINT64 fenceValue = 0;
    HANDLE event = nullptr;

    void Wait()
    {
        if (fence->GetCompletedValue() < fenceValue)
        {
            Check(fence->SetEventOnCompletion(fenceValue, event), "SetEventOnCompletion");
            WaitForSingleObject(event, 10000);
        }
    }

    void Flush()
    {
        Check(queue->Signal(fence.Get(), ++fenceValue), "Signal");
        Wait();
    }
};

std::vector<ComPtr<IDXGIAdapter3>> Adapters()
{
    ComPtr<IDXGIFactory4> factory;
    Check(CreateDXGIFactory2(0, IID_PPV_ARGS(&factory)), "CreateDXGIFactory2");
    std::vector<ComPtr<IDXGIAdapter3>> list;
    ComPtr<IDXGIAdapter1> a;
    for (UINT i = 0; factory->EnumAdapters1(i, &a) != DXGI_ERROR_NOT_FOUND; ++i)
    {
        ComPtr<IDXGIAdapter3> a3;
        if (SUCCEEDED(a.As(&a3))) list.push_back(a3);
    }
    return list;
}

void Caps()
{
    auto list = Adapters();
    for (size_t i = 0; i < list.size(); ++i)
    {
        DXGI_ADAPTER_DESC1 d{};
        list[i]->GetDesc1(&d);
        DXGI_QUERY_VIDEO_MEMORY_INFO local{}, nonLocal{};
        list[i]->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &local);
        list[i]->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_NON_LOCAL, &nonLocal);
        ComPtr<ID3D12Device> dev;
        bool d3d12 = SUCCEEDED(D3D12CreateDevice(list[i].Get(), D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&dev)));
        Log("adapter %zu: %ls dedicated=%zu MiB localBudget=%llu MiB localUsage=%llu MiB nonLocalBudget=%llu MiB software=%d d3d12=%d\n", i, d.Description,
            d.DedicatedVideoMemory >> 20, local.Budget >> 20, local.CurrentUsage >> 20, nonLocal.Budget >> 20, (d.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) ? 1 : 0, d3d12 ? 1 : 0);
    }
}

Gpu CreateGpu(int adapterIndex)
{
    auto list = Adapters();
    if (adapterIndex < 0 || adapterIndex >= static_cast<int>(list.size())) throw std::runtime_error("no such adapter");
    Gpu g;
    g.adapter = list[adapterIndex];
    Check(D3D12CreateDevice(g.adapter.Get(), D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&g.device)), "D3D12CreateDevice");
    D3D12_COMMAND_QUEUE_DESC qd{};
    qd.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
    Check(g.device->CreateCommandQueue(&qd, IID_PPV_ARGS(&g.queue)), "CreateCommandQueue");
    g.queue->SetName(L"FixtureQueue");
    Check(g.device->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&g.fence)), "CreateFence");
    g.event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    DXGI_ADAPTER_DESC1 d{};
    g.adapter->GetDesc1(&d);
    Log("adapter %d: %ls\n", adapterIndex, d.Description);
    return g;
}

ComPtr<ID3D12Resource> CreateBuffer(ID3D12Device* device, UINT64 bytes, const wchar_t* name)
{
    D3D12_HEAP_PROPERTIES hp{};
    hp.Type = D3D12_HEAP_TYPE_DEFAULT;
    D3D12_RESOURCE_DESC rd{};
    rd.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
    rd.Width = bytes;
    rd.Height = 1;
    rd.DepthOrArraySize = 1;
    rd.MipLevels = 1;
    rd.SampleDesc.Count = 1;
    rd.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    ComPtr<ID3D12Resource> r;
    Check(device->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &rd, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&r)), "CreateCommittedResource");
    r->SetName(name);
    return r;
}

void ResidencyRun(int adapterIndex, double seconds, int intervalMs)
{
    Gpu g = CreateGpu(adapterIndex);
    std::vector<ComPtr<ID3D12Pageable>> objects;
    std::vector<ComPtr<ID3D12Resource>> buffers;
    std::vector<ComPtr<ID3D12Heap>> heaps;
    for (int i = 0; i < kBuffers; ++i)
    {
        wchar_t name[64];
        swprintf_s(name, L"ResidencyBuffer%d", i);
        buffers.push_back(CreateBuffer(g.device.Get(), kObjectBytes, name));
        objects.push_back(buffers.back());
    }
    for (int i = 0; i < kHeaps; ++i)
    {
        D3D12_HEAP_DESC hd{};
        hd.SizeInBytes = kObjectBytes;
        hd.Properties.Type = D3D12_HEAP_TYPE_DEFAULT;
        hd.Flags = D3D12_HEAP_FLAG_ALLOW_ONLY_BUFFERS;
        ComPtr<ID3D12Heap> h;
        Check(g.device->CreateHeap(&hd, IID_PPV_ARGS(&h)), "CreateHeap");
        wchar_t name[64];
        swprintf_s(name, L"ResidencyHeap%d", i);
        h->SetName(name);
        heaps.push_back(h);
        objects.push_back(h);
    }
    std::vector<ID3D12Pageable*> all, some;
    for (auto& o : objects) all.push_back(o.Get());
    some = {buffers[0].Get(), buffers[1].Get(), heaps[0].Get()}; // 2 buffers + 1 heap
    std::vector<D3D12_RESIDENCY_PRIORITY> high(all.size(), D3D12_RESIDENCY_PRIORITY_HIGH), normal(all.size(), D3D12_RESIDENCY_PRIORITY_NORMAL);
    Log("residency objects=%zu (%d buffers, %d heaps, %llu MiB each) subset=%zu\n", all.size(), kBuffers, kHeaps, kObjectBytes >> 20, some.size());

    auto deadline = std::chrono::steady_clock::now() + std::chrono::duration<double>(seconds);
    unsigned round = 0;
    while (std::chrono::steady_clock::now() < deadline)
    {
        PIXBeginEvent(PIX_COLOR_INDEX(1), "Round");
        PIXBeginEvent(PIX_COLOR_INDEX(2), "EvictAll");
        Check(g.device->Evict(static_cast<UINT>(all.size()), all.data()), "Evict(all)");
        PIXEndEvent();
        PIXBeginEvent(PIX_COLOR_INDEX(3), "MakeResidentAll");
        Check(g.device->MakeResident(static_cast<UINT>(all.size()), all.data()), "MakeResident(all)");
        PIXEndEvent();
        PIXBeginEvent(PIX_COLOR_INDEX(4), "EvictSubset");
        Check(g.device->Evict(static_cast<UINT>(some.size()), some.data()), "Evict(subset)");
        PIXEndEvent();
        PIXBeginEvent(PIX_COLOR_INDEX(5), "EnqueueMakeResidentSubset");
        ++g.fenceValue;
        Check(g.device->EnqueueMakeResident(D3D12_RESIDENCY_FLAG_NONE, static_cast<UINT>(some.size()), some.data(), g.fence.Get(), g.fenceValue), "EnqueueMakeResident");
        g.Wait();
        PIXEndEvent();
        PIXBeginEvent(PIX_COLOR_INDEX(6), "SetResidencyPriority");
        Check(g.device->SetResidencyPriority(static_cast<UINT>(all.size()), all.data(), (round & 1) ? normal.data() : high.data()), "SetResidencyPriority");
        PIXEndEvent();
        PIXEndEvent();
        Log("round %u residency evict=%zu makeResident=%zu evict=%zu enqueueMakeResident=%zu priority=%s\n", round, all.size(), all.size(), some.size(), some.size(),
            (round & 1) ? "NORMAL" : "HIGH");
        ++round;
        std::this_thread::sleep_for(std::chrono::milliseconds(intervalMs));
    }
    g.Flush();
    Log("rounds %u\n", round);
}

// Over-budget residency: allocate committed buffers past the adapter's local budget (bounded by
// --pressure-mb), then every round reference all of them from one command list (a 256-byte copy each)
// so the video memory manager has to page / demote allocations. No resource is read out of bounds.
void PressureRun(int adapterIndex, double seconds, int intervalMs, UINT64 capMb)
{
    Gpu g = CreateGpu(adapterIndex);
    DXGI_QUERY_VIDEO_MEMORY_INFO local{};
    g.adapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &local);
    constexpr UINT64 chunk = 64ull << 20;
    UINT64 target = std::min<UINT64>(local.Budget + (2ull << 30), capMb << 20); // 2 GiB over budget
    std::vector<ComPtr<ID3D12Resource>> buffers;
    for (UINT64 total = 0; total < target; total += chunk)
    {
        wchar_t name[64];
        swprintf_s(name, L"PressureBuffer%zu", buffers.size());
        buffers.push_back(CreateBuffer(g.device.Get(), chunk, name));
    }
    auto sink = CreateBuffer(g.device.Get(), 256ull * buffers.size(), L"PressureSink");
    Log("pressure localBudget=%llu MiB buffers=%zu x %llu MiB = %llu MiB\n", local.Budget >> 20, buffers.size(), chunk >> 20, (buffers.size() * chunk) >> 20);

    ComPtr<ID3D12CommandAllocator> alloc;
    Check(g.device->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&alloc)), "CreateCommandAllocator");
    ComPtr<ID3D12GraphicsCommandList> cl;
    Check(g.device->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, alloc.Get(), nullptr, IID_PPV_ARGS(&cl)), "CreateCommandList");
    cl->Close();

    auto deadline = std::chrono::steady_clock::now() + std::chrono::duration<double>(seconds);
    unsigned round = 0;
    while (std::chrono::steady_clock::now() < deadline)
    {
        PIXBeginEvent(PIX_COLOR_INDEX(1), "Round");
        Check(alloc->Reset(), "Reset");
        Check(cl->Reset(alloc.Get(), nullptr), "Reset(cl)");
        for (size_t i = 0; i < buffers.size(); ++i) cl->CopyBufferRegion(sink.Get(), 256ull * i, buffers[i].Get(), 0, 256);
        Check(cl->Close(), "Close");
        ID3D12CommandList* lists[] = {cl.Get()};
        g.queue->ExecuteCommandLists(1, lists);
        g.Flush();
        DXGI_QUERY_VIDEO_MEMORY_INFO now{};
        g.adapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &now);
        PIXEndEvent();
        Log("round %u pressure copies=%zu localUsage=%llu MiB localBudget=%llu MiB\n", round, buffers.size(), now.CurrentUsage >> 20, now.Budget >> 20);
        ++round;
        std::this_thread::sleep_for(std::chrono::milliseconds(intervalMs));
    }
    Log("rounds %u\n", round);
}

const char* Arg(int argc, char** argv, const char* name, const char* fallback)
{
    for (int i = 2; i + 1 < argc; ++i)
        if (std::strcmp(argv[i], name) == 0) return argv[i + 1];
    return fallback;
}
} // namespace

int main(int argc, char** argv)
{
    if (argc < 2)
    {
        std::fprintf(stderr, "usage: timing-memory-fixture.exe caps|pagefaults|pixalloc|residency|pressure [--seconds S] [--interval-ms N] [--out DIR] [--adapter I] [--pressure-mb M]\n");
        return 2;
    }
    std::string mode = argv[1];
    double seconds = std::atof(Arg(argc, argv, "--seconds", "8"));
    int intervalMs = std::atoi(Arg(argc, argv, "--interval-ms", "200"));
    std::string out = Arg(argc, argv, "--out", ".");
    int adapter = std::atoi(Arg(argc, argv, "--adapter", "0"));
    UINT64 pressureMb = static_cast<UINT64>(std::atoll(Arg(argc, argv, "--pressure-mb", "20480")));
    SetThreadDescription(GetCurrentThread(), L"FixtureMain");
    if (mode != "caps")
    {
        std::string path = out + "\\timing-memory-" + mode + ".log";
        if (fopen_s(&g_log, path.c_str(), "w") != 0) g_log = nullptr;
    }
    try
    {
        Log("mode %s pid %lu tid %lu seconds %.1f intervalMs %d\n", mode.c_str(), GetCurrentProcessId(), GetCurrentThreadId(), seconds, intervalMs);
        if (mode == "caps") Caps();
        else if (mode == "pagefaults" || mode == "pixalloc")
        {
            auto deadline = std::chrono::steady_clock::now() + std::chrono::duration<double>(seconds);
            unsigned round = 0;
            while (std::chrono::steady_clock::now() < deadline)
            {
                if (mode == "pagefaults") PageFaultRound(round); else PixAllocRound(round);
                ++round;
                std::this_thread::sleep_for(std::chrono::milliseconds(intervalMs));
            }
            Log("rounds %u\n", round);
        }
        else if (mode == "residency") ResidencyRun(adapter, seconds, intervalMs);
        else if (mode == "pressure") PressureRun(adapter, seconds, intervalMs, pressureMb);
        else throw std::runtime_error("unknown mode " + mode);
    }
    catch (const std::exception& e)
    {
        Log("error: %s\n", e.what());
        if (g_log) std::fclose(g_log);
        return 1;
    }
    if (g_log) std::fclose(g_log);
    return 0;
}
