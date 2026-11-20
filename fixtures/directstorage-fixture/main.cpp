// pix-cli DirectStorage fixture (batch P): a fixed DirectStorage request script for PIX timing captures.
// Built twice, against DirectStorage 1.3.0 and 1.4.0-preview2 (see README.md); the script is the same.
//
// Usage: directstorage-fixture.exe [--seconds S] [--interval-ms N] [--out DIR] [--adapter I]
//
// Startup (before the first round) writes into --out:
//   ds-a.bin  1 MiB      byte i = i & 0xFF
//   ds-b.bin  256 KiB    byte i = (i * 7) & 0xFF
//   ds-c.bin  4 MiB      byte i = (i >> 8) & 0xFF
//   ds-d.gdf  GDeflate-compressed 1 MiB (uncompressed byte i = (i >> 12) & 0xFF), one compressed stream
// Every round (one PIX CPU event "Round" on thread "FixtureMain"):
//   queue "FixtureFileQueue" (source file):
//     a     ds-a.bin [0, 1 MiB)            -> CPU memory
//     b0-b3 ds-b.bin 64 KiB at 0, 64K, 128K, 192K -> CPU memory
//     c     ds-c.bin [0, 4 MiB)            -> GPU buffer "DsBufferC"
//     d     ds-d.gdf (GDeflate, 1 MiB out) -> GPU buffer "DsBufferD"
//     status array "FixtureStatus" entry, fence signal, Submit
//   queue "FixtureMemoryQueue" (source memory):
//     m     256 KiB CPU memory             -> GPU buffer "DsBufferM"
//     fence signal, Submit
// The round waits for both fences and checks the status entry and the CPU results.

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d12.h>
#include <dxgi1_6.h>
#include <wrl/client.h>
#include <dstorage.h>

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
constexpr UINT32 kA = 1u << 20;
constexpr UINT32 kB = 256u << 10;
constexpr UINT32 kBChunk = 64u << 10;
constexpr UINT32 kC = 4u << 20;
constexpr UINT32 kD = 1u << 20;
constexpr UINT32 kM = 256u << 10;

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

std::vector<uint8_t> Pattern(UINT32 size, int kind)
{
    std::vector<uint8_t> v(size);
    for (UINT32 i = 0; i < size; ++i)
        v[i] = static_cast<uint8_t>(kind == 0 ? (i & 0xFF) : kind == 1 ? ((i * 7) & 0xFF) : kind == 2 ? ((i >> 8) & 0xFF) : ((i >> 12) & 0xFF));
    return v;
}

void WriteFile(const std::wstring& path, const void* data, size_t size)
{
    FILE* f = nullptr;
    if (_wfopen_s(&f, path.c_str(), L"wb") != 0 || !f) throw std::runtime_error("cannot write data file");
    std::fwrite(data, 1, size, f);
    std::fclose(f);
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

const char* Arg(int argc, char** argv, const char* name, const char* fallback)
{
    for (int i = 1; i + 1 < argc; ++i)
        if (std::strcmp(argv[i], name) == 0) return argv[i + 1];
    return fallback;
}

DSTORAGE_REQUEST FileToMemory(IDStorageFile* file, UINT64 offset, UINT32 size, void* dst, const char* name, UINT64 tag)
{
    DSTORAGE_REQUEST r{};
    r.Options.SourceType = DSTORAGE_REQUEST_SOURCE_FILE;
    r.Options.DestinationType = DSTORAGE_REQUEST_DESTINATION_MEMORY;
    r.Source.File.Source = file;
    r.Source.File.Offset = offset;
    r.Source.File.Size = size;
    r.Destination.Memory.Buffer = dst;
    r.Destination.Memory.Size = size;
    r.UncompressedSize = size;
    r.CancellationTag = tag;
    r.Name = name;
    return r;
}
} // namespace

int main(int argc, char** argv)
{
    double seconds = std::atof(Arg(argc, argv, "--seconds", "8"));
    int intervalMs = std::atoi(Arg(argc, argv, "--interval-ms", "200"));
    std::string out = Arg(argc, argv, "--out", ".");
    int adapterIndex = std::atoi(Arg(argc, argv, "--adapter", "0"));
    SetThreadDescription(GetCurrentThread(), L"FixtureMain");
    std::string logPath = out + "\\directstorage-fixture.log";
    if (fopen_s(&g_log, logPath.c_str(), "w") != 0) g_log = nullptr;
    try
    {
        Log("mode directstorage pid %lu tid %lu seconds %.1f intervalMs %d sdk %s\n", GetCurrentProcessId(), GetCurrentThreadId(), seconds, intervalMs, FIXTURE_DSTORAGE_VERSION);
        std::wstring dir(out.begin(), out.end());
        auto a = Pattern(kA, 0), b = Pattern(kB, 1), c = Pattern(kC, 2), d = Pattern(kD, 3), m = Pattern(kM, 0);
        WriteFile(dir + L"\\ds-a.bin", a.data(), a.size());
        WriteFile(dir + L"\\ds-b.bin", b.data(), b.size());
        WriteFile(dir + L"\\ds-c.bin", c.data(), c.size());

        ComPtr<IDStorageCompressionCodec> codec;
        Check(DStorageCreateCompressionCodec(DSTORAGE_COMPRESSION_FORMAT_GDEFLATE, 0, IID_PPV_ARGS(&codec)), "DStorageCreateCompressionCodec");
        std::vector<uint8_t> dz(codec->CompressBufferBound(d.size()));
        size_t dzSize = 0;
        Check(codec->CompressBuffer(d.data(), d.size(), DSTORAGE_COMPRESSION_DEFAULT, dz.data(), dz.size(), &dzSize), "CompressBuffer");
        WriteFile(dir + L"\\ds-d.gdf", dz.data(), dzSize);
        Log("files a=%u b=%u c=%u d.gdf=%zu (uncompressed %u)\n", kA, kB, kC, dzSize, kD);

        ComPtr<IDXGIFactory4> factory;
        Check(CreateDXGIFactory2(0, IID_PPV_ARGS(&factory)), "CreateDXGIFactory2");
        ComPtr<IDXGIAdapter1> adapter;
        Check(factory->EnumAdapters1(adapterIndex, &adapter), "EnumAdapters1");
        ComPtr<ID3D12Device> device;
        Check(D3D12CreateDevice(adapter.Get(), D3D_FEATURE_LEVEL_12_0, IID_PPV_ARGS(&device)), "D3D12CreateDevice");
        ComPtr<ID3D12Fence> fence, memFenceObj;
        Check(device->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&fence)), "CreateFence");
        Check(device->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&memFenceObj)), "CreateFence");
        HANDLE event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        auto bufC = CreateBuffer(device.Get(), kC, L"DsBufferC");
        auto bufD = CreateBuffer(device.Get(), kD, L"DsBufferD");
        auto bufM = CreateBuffer(device.Get(), kM, L"DsBufferM");

        ComPtr<IDStorageFactory> ds;
        Check(DStorageGetFactory(IID_PPV_ARGS(&ds)), "DStorageGetFactory");
        ComPtr<IDStorageFile> fa, fb, fc, fd;
        Check(ds->OpenFile((dir + L"\\ds-a.bin").c_str(), IID_PPV_ARGS(&fa)), "OpenFile a");
        Check(ds->OpenFile((dir + L"\\ds-b.bin").c_str(), IID_PPV_ARGS(&fb)), "OpenFile b");
        Check(ds->OpenFile((dir + L"\\ds-c.bin").c_str(), IID_PPV_ARGS(&fc)), "OpenFile c");
        Check(ds->OpenFile((dir + L"\\ds-d.gdf").c_str(), IID_PPV_ARGS(&fd)), "OpenFile d");

        DSTORAGE_QUEUE_DESC qd{};
        qd.SourceType = DSTORAGE_REQUEST_SOURCE_FILE;
        qd.Capacity = DSTORAGE_MAX_QUEUE_CAPACITY;
        qd.Priority = DSTORAGE_PRIORITY_NORMAL;
        qd.Name = "FixtureFileQueue";
        qd.Device = device.Get();
        ComPtr<IDStorageQueue2> fileQueue;
        Check(ds->CreateQueue(&qd, IID_PPV_ARGS(&fileQueue)), "CreateQueue(file)");
        qd.SourceType = DSTORAGE_REQUEST_SOURCE_MEMORY;
        qd.Name = "FixtureMemoryQueue";
        ComPtr<IDStorageQueue3> memQueue;
        Check(ds->CreateQueue(&qd, IID_PPV_ARGS(&memQueue)), "CreateQueue(memory)");
        qd.SourceType = DSTORAGE_REQUEST_SOURCE_FILE;
        qd.Name = "FixtureErrorQueue";
        ComPtr<IDStorageQueue> errQueue;
        Check(ds->CreateQueue(&qd, IID_PPV_ARGS(&errQueue)), "CreateQueue(error)");
        qd.Name = "FixtureCancelQueue";
        qd.Priority = DSTORAGE_PRIORITY_LOW;
        ComPtr<IDStorageQueue> cancelQueue;
        Check(ds->CreateQueue(&qd, IID_PPV_ARGS(&cancelQueue)), "CreateQueue(cancel)");
        ComPtr<IDStorageStatusArray> status, errStatus;
        Check(ds->CreateStatusArray(2, "FixtureStatus", IID_PPV_ARGS(&status)), "CreateStatusArray");
        Check(ds->CreateStatusArray(1, "FixtureErrorStatus", IID_PPV_ARGS(&errStatus)), "CreateStatusArray(error)");
        ComPtr<ID3D12Fence> errFenceObj, cancelFenceObj, gateFence;
        Check(device->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&errFenceObj)), "CreateFence");
        Check(device->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&cancelFenceObj)), "CreateFence");
        Check(device->CreateFence(1, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&gateFence)), "CreateFence"); // already at 1: the batch never waits
        HANDLE memDone = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        Log("gdeflateSupport=0x%x\n", static_cast<unsigned>(fileQueue->GetCompressionSupport(DSTORAGE_COMPRESSION_FORMAT_GDEFLATE)));

        std::vector<uint8_t> ra(kA), rb(kB), rbatch(2 * kBChunk), rerr(kBChunk), rcancel(2 * kBChunk);
        UINT64 fenceValue = 0;
        auto deadline = std::chrono::steady_clock::now() + std::chrono::duration<double>(seconds);
        unsigned round = 0;
        while (std::chrono::steady_clock::now() < deadline)
        {
            PIXBeginEvent(PIX_COLOR_INDEX(1), "Round");
            const UINT64 tag = static_cast<UINT64>(round) << 16;
            const UINT32 statusIndex = round & 1;
            std::memset(ra.data(), 0, ra.size());
            std::memset(rb.data(), 0, rb.size());
            auto ra1 = FileToMemory(fa.Get(), 0, kA, ra.data(), "a", tag | 0x101);
            fileQueue->EnqueueRequest(&ra1);
            const char* bNames[] = {"b0", "b1", "b2", "b3"};
            for (UINT32 i = 0; i < kB / kBChunk; ++i)
            {
                auto r = FileToMemory(fb.Get(), static_cast<UINT64>(i) * kBChunk, kBChunk, rb.data() + i * kBChunk, bNames[i], tag | (0x102 + i));
                fileQueue->EnqueueRequest(&r);
            }
            DSTORAGE_REQUEST rc{};
            rc.Options.SourceType = DSTORAGE_REQUEST_SOURCE_FILE;
            rc.Options.DestinationType = DSTORAGE_REQUEST_DESTINATION_BUFFER;
            rc.Source.File.Source = fc.Get();
            rc.Source.File.Offset = 0;
            rc.Source.File.Size = kC;
            rc.Destination.Buffer.Resource = bufC.Get();
            rc.Destination.Buffer.Offset = 0;
            rc.Destination.Buffer.Size = kC;
            rc.UncompressedSize = kC;
            rc.CancellationTag = tag | 0x106;
            rc.Name = "c";
            fileQueue->EnqueueRequest(&rc);
            DSTORAGE_REQUEST rd{};
            rd.Options.CompressionFormat = DSTORAGE_COMPRESSION_FORMAT_GDEFLATE;
            rd.Options.SourceType = DSTORAGE_REQUEST_SOURCE_FILE;
            rd.Options.DestinationType = DSTORAGE_REQUEST_DESTINATION_BUFFER;
            rd.Source.File.Source = fd.Get();
            rd.Source.File.Offset = 0;
            rd.Source.File.Size = static_cast<UINT32>(dzSize);
            rd.Destination.Buffer.Resource = bufD.Get();
            rd.Destination.Buffer.Offset = 0;
            rd.Destination.Buffer.Size = kD;
            rd.UncompressedSize = kD;
            rd.CancellationTag = tag | 0x107;
            rd.Name = "d";
            fileQueue->EnqueueRequest(&rd);
            fileQueue->EnqueueStatus(status.Get(), statusIndex);
            UINT64 value = ++fenceValue;
            fileQueue->EnqueueSignal(fence.Get(), value);
            fileQueue->Submit();

            DSTORAGE_REQUEST rm{};
            rm.Options.SourceType = DSTORAGE_REQUEST_SOURCE_MEMORY;
            rm.Options.DestinationType = DSTORAGE_REQUEST_DESTINATION_BUFFER;
            rm.Source.Memory.Source = m.data();
            rm.Source.Memory.Size = kM;
            rm.Destination.Buffer.Resource = bufM.Get();
            rm.Destination.Buffer.Offset = 0;
            rm.Destination.Buffer.Size = kM;
            rm.UncompressedSize = kM;
            rm.CancellationTag = tag | 0x201;
            rm.Name = "m";
            memQueue->EnqueueRequest(&rm);
            DSTORAGE_REQUEST batch[2] = {};
            for (int i = 0; i < 2; ++i)
            {
                batch[i].Options.SourceType = DSTORAGE_REQUEST_SOURCE_MEMORY;
                batch[i].Options.DestinationType = DSTORAGE_REQUEST_DESTINATION_MEMORY;
                batch[i].Source.Memory.Source = m.data() + i * kBChunk;
                batch[i].Source.Memory.Size = kBChunk;
                batch[i].Destination.Memory.Buffer = rbatch.data() + i * kBChunk;
                batch[i].Destination.Memory.Size = kBChunk;
                batch[i].UncompressedSize = kBChunk;
                batch[i].CancellationTag = tag | (0x202 + i);
            }
            memQueue->EnqueueRequests(batch, 2, gateFence.Get(), 1, DSTORAGE_ENQUEUE_REQUEST_FLAG_NONE);
            memQueue->EnqueueSetEvent(memDone);
            memQueue->EnqueueSignal(memFenceObj.Get(), value);
            memQueue->Submit();

            // One request that fails: 64 KiB at the end of ds-b.bin (E_DSTORAGE_END_OF_FILE expected).
            auto re = FileToMemory(fb.Get(), kB, kBChunk, rerr.data(), "err", tag | 0x301);
            errQueue->EnqueueRequest(&re);
            errQueue->EnqueueStatus(errStatus.Get(), 0);
            errQueue->EnqueueSignal(errFenceObj.Get(), value);
            errQueue->Submit();

            // Two requests cancelled by tag before they are submitted.
            for (int i = 0; i < 2; ++i)
            {
                auto rx = FileToMemory(fa.Get(), static_cast<UINT64>(i) * kBChunk, kBChunk, rcancel.data() + i * kBChunk, "cancel", tag | 0xC0DE);
                cancelQueue->EnqueueRequest(&rx);
            }
            cancelQueue->CancelRequestsWithTag(0xFFFF, 0xC0DE);
            cancelQueue->EnqueueSignal(cancelFenceObj.Get(), value);
            cancelQueue->Submit();

            for (ID3D12Fence* f : {fence.Get(), memFenceObj.Get(), errFenceObj.Get(), cancelFenceObj.Get()})
                if (f->GetCompletedValue() < value)
                {
                    Check(f->SetEventOnCompletion(value, event), "SetEventOnCompletion");
                    WaitForSingleObject(event, 10000);
                }
            WaitForSingleObject(memDone, 10000);
            HRESULT st = status->GetHResult(statusIndex), est = errStatus->GetHResult(0);
            bool okA = std::memcmp(ra.data(), a.data(), kA) == 0, okB = std::memcmp(rb.data(), b.data(), kB) == 0,
                 okBatch = std::memcmp(rbatch.data(), m.data(), rbatch.size()) == 0;
            PIXEndEvent();
            DSTORAGE_ERROR_RECORD err{};
            errQueue->RetrieveErrorRecord(&err);
            Log("round %u tag 0x%llx fileQueue requests=7 statusIndex=%u status=0x%08lX memoryQueue requests=1+batch2 setEvent=1 errorQueue requests=1 status=0x%08lX failures=%u "
                "cancelQueue requests=2 cancelled cpuResultsOk=%d\n",
                round, static_cast<unsigned long long>(tag), statusIndex, static_cast<unsigned long>(st), static_cast<unsigned long>(est), err.FailureCount,
                okA && okB && okBatch ? 1 : 0);
            ++round;
            std::this_thread::sleep_for(std::chrono::milliseconds(intervalMs));
        }
        Log("rounds %u\n", round);
        fileQueue->Close();
        memQueue->Close();
        errQueue->Close();
        cancelQueue->Close();
        fa->Close(); fb->Close(); fc->Close(); fd->Close();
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
