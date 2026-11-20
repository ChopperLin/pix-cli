// pix-cli deterministic DXR (and optional work graph) fixture.
//
// Renders the same frame every time so captures have exact expected answers (see README.md):
//   Frame
//     BuildPass       build FixtureRtBlas (one triangle), UAV barrier,
//                     build FixtureRtTlas (two instances of the BLAS), UAV barrier
//     RayPass         DispatchRays(256, 256, 1) into FixtureRtOutput: red / green where instance
//                     0 / 1 is hit (hit record root constants), blue where rays miss
//     WorkGraphPass   only with FIXTURE_WORK_GRAPH=1: DispatchGraph, wgOut[i] = 100 + 10 * i
//     PresentCopy     copy FixtureRtOutput to the back buffer
//   Present
//
// Usage: d3d12-rt-fixture.exe [--frames N] [--seconds S] [--caps]
//   (or environment FIXTURE_FRAMES / FIXTURE_SECONDS / FIXTURE_WORK_GRAPH=1)
//   --caps prints the device's raytracing and work graph tiers and exits.

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d12.h>
#include <dxgi1_6.h>
#include <wrl/client.h>

#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <iterator>
#include <stdexcept>
#include <string>
#include <vector>

#if FIXTURE_USE_PIX
#define USE_PIX 1
#include <pix3.h>
#endif

using Microsoft::WRL::ComPtr;

namespace
{
constexpr UINT kWidth = 256;
constexpr UINT kHeight = 256;
constexpr UINT kBackBufferCount = 2;
constexpr DXGI_FORMAT kColorFormat = DXGI_FORMAT_R8G8B8A8_UNORM;
constexpr UINT kWorkGraphElements = 4;

// Shader table layout (bytes). Identifiers are D3D12_SHADER_IDENTIFIER_SIZE_IN_BYTES = 32.
constexpr UINT64 kRayGenOffset = 0, kRayGenSize = 32;
constexpr UINT64 kMissOffset = 64, kMissStride = 32, kMissSize = 32;
constexpr UINT64 kHitOffset = 128, kHitStride = 64, kHitSize = 128;
constexpr UINT64 kShaderTableSize = 256;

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

void GpuBegin(ID3D12GraphicsCommandList* cl, const char* name, UINT colorIndex)
{
#if FIXTURE_USE_PIX
    PIXBeginEvent(cl, PIX_COLOR_INDEX(static_cast<BYTE>(colorIndex)), name);
#else
    (void)colorIndex;
    std::wstring w(name, name + std::strlen(name));
    cl->BeginEvent(0, w.c_str(), static_cast<UINT>((w.size() + 1) * sizeof(wchar_t)));
#endif
}

void GpuEnd(ID3D12GraphicsCommandList* cl)
{
#if FIXTURE_USE_PIX
    PIXEndEvent(cl);
#else
    cl->EndEvent();
#endif
}

D3D12_RESOURCE_BARRIER Transition(ID3D12Resource* r, D3D12_RESOURCE_STATES before, D3D12_RESOURCE_STATES after)
{
    D3D12_RESOURCE_BARRIER b{};
    b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    b.Transition.pResource = r;
    b.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
    b.Transition.StateBefore = before;
    b.Transition.StateAfter = after;
    return b;
}

D3D12_RESOURCE_BARRIER UavBarrier(ID3D12Resource* r)
{
    D3D12_RESOURCE_BARRIER b{};
    b.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV;
    b.UAV.pResource = r;
    return b;
}

D3D12_HEAP_PROPERTIES HeapProps(D3D12_HEAP_TYPE type)
{
    D3D12_HEAP_PROPERTIES p{};
    p.Type = type;
    return p;
}

D3D12_RESOURCE_DESC BufferDesc(UINT64 size, D3D12_RESOURCE_FLAGS flags = D3D12_RESOURCE_FLAG_NONE)
{
    D3D12_RESOURCE_DESC d{};
    d.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
    d.Width = size;
    d.Height = 1;
    d.DepthOrArraySize = 1;
    d.MipLevels = 1;
    d.SampleDesc.Count = 1;
    d.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    d.Flags = flags;
    return d;
}

UINT64 Align(UINT64 v, UINT64 a) { return (v + a - 1) / a * a; }

std::wstring ExeDir()
{
    wchar_t path[MAX_PATH];
    GetModuleFileNameW(nullptr, path, MAX_PATH);
    std::wstring s(path);
    return s.substr(0, s.find_last_of(L"\\/"));
}

std::vector<char> ReadFile(const std::wstring& path)
{
    std::ifstream f(path, std::ios::binary);
    if (!f) throw std::runtime_error("cannot read compiled shader library next to the exe");
    return std::vector<char>(std::istreambuf_iterator<char>(f), std::istreambuf_iterator<char>());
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

struct Options
{
    long long frames = 0;
    double seconds = 0;
    bool workGraph = false;
    bool caps = false;
};

Options ParseOptions(int argc, wchar_t** argv)
{
    Options o;
    wchar_t buf[64];
    if (GetEnvironmentVariableW(L"FIXTURE_FRAMES", buf, 64) > 0) o.frames = _wtoll(buf);
    if (GetEnvironmentVariableW(L"FIXTURE_SECONDS", buf, 64) > 0) o.seconds = _wtof(buf);
    if (GetEnvironmentVariableW(L"FIXTURE_WORK_GRAPH", buf, 64) > 0) o.workGraph = std::wcscmp(buf, L"1") == 0;
    for (int i = 1; i < argc; ++i)
    {
        std::wstring a = argv[i];
        if (a == L"--frames" && i + 1 < argc) o.frames = _wtoll(argv[++i]);
        else if (a == L"--seconds" && i + 1 < argc) o.seconds = _wtof(argv[++i]);
        else if (a == L"--caps") o.caps = true;
        else throw std::runtime_error("unknown argument");
    }
    return o;
}

ComPtr<ID3D12Device5> CreateDevice(ComPtr<IDXGIFactory6>& factory)
{
    Check(CreateDXGIFactory2(0, IID_PPV_ARGS(&factory)), "CreateDXGIFactory2");
    ComPtr<IDXGIAdapter1> adapter;
    Check(factory->EnumAdapterByGpuPreference(0, DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE, IID_PPV_ARGS(&adapter)), "EnumAdapterByGpuPreference");
    ComPtr<ID3D12Device5> device;
    Check(D3D12CreateDevice(adapter.Get(), D3D_FEATURE_LEVEL_12_0, IID_PPV_ARGS(&device)), "D3D12CreateDevice");
    return device;
}

D3D12_RAYTRACING_TIER RaytracingTier(ID3D12Device5* device)
{
    D3D12_FEATURE_DATA_D3D12_OPTIONS5 o5{};
    if (FAILED(device->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS5, &o5, sizeof(o5)))) return D3D12_RAYTRACING_TIER_NOT_SUPPORTED;
    return o5.RaytracingTier;
}

D3D12_WORK_GRAPHS_TIER WorkGraphsTier(ID3D12Device5* device)
{
    D3D12_FEATURE_DATA_D3D12_OPTIONS21 o21{};
    if (FAILED(device->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS21, &o21, sizeof(o21)))) return D3D12_WORK_GRAPHS_TIER_NOT_SUPPORTED;
    return o21.WorkGraphsTier;
}

class Fixture
{
public:
    Fixture(HWND hwnd, bool workGraph) : workGraph_(workGraph) { Init(hwnd); }

    ~Fixture() { WaitForGpu(); CloseHandle(fenceEvent_); }

    void RenderFrame()
    {
        Check(allocator_->Reset(), "allocator Reset");
        Check(list_->Reset(allocator_.Get(), nullptr), "list Reset");
        ID3D12GraphicsCommandList4* cl = list_.Get();

        GpuBegin(cl, "Frame", 0);

        {
            GpuBegin(cl, "BuildPass", 1);
            cl->BuildRaytracingAccelerationStructure(&blasBuild_, 0, nullptr);
            D3D12_RESOURCE_BARRIER b1 = UavBarrier(blas_.Get());
            cl->ResourceBarrier(1, &b1);
            cl->BuildRaytracingAccelerationStructure(&tlasBuild_, 0, nullptr);
            D3D12_RESOURCE_BARRIER b2 = UavBarrier(tlas_.Get());
            cl->ResourceBarrier(1, &b2);
            GpuEnd(cl);
        }

        ID3D12DescriptorHeap* heaps[] = {srvUavHeap_.Get()};
        cl->SetDescriptorHeaps(1, heaps);

        {
            GpuBegin(cl, "RayPass", 2);
            cl->SetComputeRootSignature(globalRootSig_.Get());
            cl->SetComputeRootDescriptorTable(0, srvUavHeap_->GetGPUDescriptorHandleForHeapStart());
            cl->SetComputeRootShaderResourceView(1, tlas_->GetGPUVirtualAddress());
            cl->SetPipelineState1(stateObject_.Get());
            D3D12_DISPATCH_RAYS_DESC rays{};
            const D3D12_GPU_VIRTUAL_ADDRESS table = shaderTable_->GetGPUVirtualAddress();
            rays.RayGenerationShaderRecord = {table + kRayGenOffset, kRayGenSize};
            rays.MissShaderTable = {table + kMissOffset, kMissSize, kMissStride};
            rays.HitGroupTable = {table + kHitOffset, kHitSize, kHitStride};
            rays.Width = kWidth;
            rays.Height = kHeight;
            rays.Depth = 1;
            cl->DispatchRays(&rays);
            GpuEnd(cl);
        }

        if (workGraph_)
        {
            GpuBegin(cl, "WorkGraphPass", 4);
            cl->SetComputeRootSignature(wgRootSig_.Get());
            cl->SetComputeRootUnorderedAccessView(0, wgOut_->GetGPUVirtualAddress());
            D3D12_SET_PROGRAM_DESC sp{};
            sp.Type = D3D12_PROGRAM_TYPE_WORK_GRAPH;
            sp.WorkGraph.ProgramIdentifier = wgProgram_;
            sp.WorkGraph.Flags = D3D12_SET_WORK_GRAPH_FLAG_INITIALIZE;
            sp.WorkGraph.BackingMemory = {wgBacking_->GetGPUVirtualAddress(), wgBackingSize_};
            list10_->SetProgram(&sp);
            const uint32_t entry[1] = {100u};
            D3D12_DISPATCH_GRAPH_DESC dg{};
            dg.Mode = D3D12_DISPATCH_MODE_NODE_CPU_INPUT;
            dg.NodeCPUInput.EntrypointIndex = 0;
            dg.NodeCPUInput.NumRecords = 1;
            dg.NodeCPUInput.pRecords = entry;
            dg.NodeCPUInput.RecordStrideInBytes = sizeof(entry);
            list10_->DispatchGraph(&dg);
            D3D12_RESOURCE_BARRIER b = UavBarrier(wgOut_.Get());
            cl->ResourceBarrier(1, &b);
            GpuEnd(cl);
        }

        {
            GpuBegin(cl, "PresentCopy", 3);
            UINT bb = swapChain_->GetCurrentBackBufferIndex();
            D3D12_RESOURCE_BARRIER pre[] = {
                Transition(output_.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE),
                Transition(backBuffers_[bb].Get(), D3D12_RESOURCE_STATE_PRESENT, D3D12_RESOURCE_STATE_COPY_DEST),
            };
            cl->ResourceBarrier(2, pre);
            cl->CopyResource(backBuffers_[bb].Get(), output_.Get());
            D3D12_RESOURCE_BARRIER post[] = {
                Transition(output_.Get(), D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS),
                Transition(backBuffers_[bb].Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_PRESENT),
            };
            cl->ResourceBarrier(2, post);
            GpuEnd(cl);
        }

        GpuEnd(cl); // Frame
        Check(list_->Close(), "list Close");

        ID3D12CommandList* lists[] = {cl};
        queue_->ExecuteCommandLists(1, lists);
        Check(swapChain_->Present(1, 0), "Present");
        WaitForGpu();
    }

private:
    void Init(HWND hwnd)
    {
        ComPtr<IDXGIFactory6> factory;
        device_ = CreateDevice(factory);
        Name(device_.Get(), L"FixtureRtDevice");
        if (RaytracingTier(device_.Get()) < D3D12_RAYTRACING_TIER_1_0) throw std::runtime_error("device has no DXR support");
        if (workGraph_ && WorkGraphsTier(device_.Get()) < D3D12_WORK_GRAPHS_TIER_1_0)
            throw std::runtime_error("FIXTURE_WORK_GRAPH=1 but the D3D12 runtime/device reports no work graph support");

        D3D12_COMMAND_QUEUE_DESC qd{};
        qd.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
        Check(device_->CreateCommandQueue(&qd, IID_PPV_ARGS(&queue_)), "CreateCommandQueue");
        Name(queue_.Get(), L"FixtureRtDirectQueue");

        DXGI_SWAP_CHAIN_DESC1 sd{};
        sd.Width = kWidth;
        sd.Height = kHeight;
        sd.Format = kColorFormat;
        sd.SampleDesc.Count = 1;
        sd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        sd.BufferCount = kBackBufferCount;
        sd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        ComPtr<IDXGISwapChain1> sc1;
        Check(factory->CreateSwapChainForHwnd(queue_.Get(), hwnd, &sd, nullptr, nullptr, &sc1), "CreateSwapChainForHwnd");
        Check(sc1.As(&swapChain_), "IDXGISwapChain3");
        factory->MakeWindowAssociation(hwnd, DXGI_MWA_NO_ALT_ENTER);
        for (UINT i = 0; i < kBackBufferCount; ++i)
        {
            Check(swapChain_->GetBuffer(i, IID_PPV_ARGS(&backBuffers_[i])), "GetBuffer");
            std::wstring n = L"FixtureRtBackBuffer" + std::to_wstring(i);
            Name(backBuffers_[i].Get(), n.c_str());
        }

        Check(device_->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&allocator_)), "CreateCommandAllocator");
        Name(allocator_.Get(), L"FixtureRtAllocator");
        Check(device_->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, allocator_.Get(), nullptr, IID_PPV_ARGS(&list_)), "CreateCommandList");
        Name(list_.Get(), L"FixtureRtCommandList");
        Check(list_->Close(), "initial Close");
        if (workGraph_) Check(list_.As(&list10_), "ID3D12GraphicsCommandList10");

        Check(device_->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&fence_)), "CreateFence");
        Name(fence_.Get(), L"FixtureRtFence");
        fenceEvent_ = CreateEventW(nullptr, FALSE, FALSE, nullptr);

        CreateOutput();
        CreateGeometryAndAccelerationStructures();
        CreateRaytracingPipeline();
        CreateShaderTable();
        if (workGraph_) CreateWorkGraph();
    }

    void CreateOutput()
    {
        D3D12_DESCRIPTOR_HEAP_DESC hd{};
        hd.Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
        hd.NumDescriptors = 1; // [0] UAV FixtureRtOutput
        hd.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
        Check(device_->CreateDescriptorHeap(&hd, IID_PPV_ARGS(&srvUavHeap_)), "srv/uav heap");
        Name(srvUavHeap_.Get(), L"FixtureRtSrvUavHeap");

        auto defaultHeap = HeapProps(D3D12_HEAP_TYPE_DEFAULT);
        D3D12_RESOURCE_DESC td{};
        td.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        td.Width = kWidth;
        td.Height = kHeight;
        td.DepthOrArraySize = 1;
        td.MipLevels = 1;
        td.Format = kColorFormat;
        td.SampleDesc.Count = 1;
        td.Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
        Check(device_->CreateCommittedResource(&defaultHeap, D3D12_HEAP_FLAG_NONE, &td, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, nullptr, IID_PPV_ARGS(&output_)), "output");
        Name(output_.Get(), L"FixtureRtOutput");
        D3D12_UNORDERED_ACCESS_VIEW_DESC uv{};
        uv.Format = kColorFormat;
        uv.ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D;
        device_->CreateUnorderedAccessView(output_.Get(), nullptr, &uv, srvUavHeap_->GetCPUDescriptorHandleForHeapStart());
    }

    ComPtr<ID3D12Resource> CreateBuffer(UINT64 size, D3D12_HEAP_TYPE heap, D3D12_RESOURCE_FLAGS flags, D3D12_RESOURCE_STATES state, const wchar_t* name)
    {
        auto hp = HeapProps(heap);
        auto desc = BufferDesc(size, flags);
        ComPtr<ID3D12Resource> r;
        Check(device_->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &desc, state, nullptr, IID_PPV_ARGS(&r)), "CreateCommittedResource");
        Name(r.Get(), name);
        return r;
    }

    void CreateGeometryAndAccelerationStructures()
    {
        // One triangle (BLAS space), 16-bit indices 0, 1, 2.
        const float verts[9] = {-0.5f, -0.5f, 0.0f, 0.0f, 0.5f, 0.0f, 0.5f, -0.5f, 0.0f};
        const uint16_t indices[4] = {0, 1, 2, 0}; // 3 used; padded to 8 bytes
        vertexBuffer_ = CreateBuffer(sizeof(verts), D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ, L"FixtureRtVertexBuffer");
        Upload(vertexBuffer_.Get(), verts, sizeof(verts));
        indexBuffer_ = CreateBuffer(sizeof(indices), D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ, L"FixtureRtIndexBuffer");
        Upload(indexBuffer_.Get(), indices, sizeof(indices));

        geometry_ = {};
        geometry_.Type = D3D12_RAYTRACING_GEOMETRY_TYPE_TRIANGLES;
        geometry_.Flags = D3D12_RAYTRACING_GEOMETRY_FLAG_OPAQUE;
        geometry_.Triangles.IndexFormat = DXGI_FORMAT_R16_UINT;
        geometry_.Triangles.VertexFormat = DXGI_FORMAT_R32G32B32_FLOAT;
        geometry_.Triangles.IndexCount = 3;
        geometry_.Triangles.VertexCount = 3;
        geometry_.Triangles.IndexBuffer = indexBuffer_->GetGPUVirtualAddress();
        geometry_.Triangles.VertexBuffer = {vertexBuffer_->GetGPUVirtualAddress(), 3 * sizeof(float)};

        D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS blasInputs{};
        blasInputs.Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL;
        blasInputs.Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE;
        blasInputs.NumDescs = 1;
        blasInputs.DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY;
        blasInputs.pGeometryDescs = &geometry_;
        D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO blasInfo{};
        device_->GetRaytracingAccelerationStructurePrebuildInfo(&blasInputs, &blasInfo);

        // Two instances of the BLAS: scale 0.5, translated to x = -0.5 (z = 0) and x = +0.5 (z = 1).
        D3D12_RAYTRACING_INSTANCE_DESC inst[2]{};
        for (int i = 0; i < 2; ++i)
        {
            inst[i].Transform[0][0] = 0.5f;
            inst[i].Transform[1][1] = 0.5f;
            inst[i].Transform[2][2] = 0.5f;
            inst[i].InstanceMask = 0xFF;
        }
        inst[0].Transform[0][3] = -0.5f;
        inst[0].InstanceID = 10;
        inst[0].InstanceContributionToHitGroupIndex = 0;
        inst[0].Flags = D3D12_RAYTRACING_INSTANCE_FLAG_NONE;
        inst[1].Transform[0][3] = 0.5f;
        inst[1].Transform[2][3] = 1.0f;
        inst[1].InstanceID = 20;
        inst[1].InstanceContributionToHitGroupIndex = 1;
        inst[1].Flags = D3D12_RAYTRACING_INSTANCE_FLAG_TRIANGLE_CULL_DISABLE;

        D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS tlasInputs{};
        tlasInputs.Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_TOP_LEVEL;
        tlasInputs.Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE;
        tlasInputs.NumDescs = 2;
        tlasInputs.DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY;
        D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO tlasInfo{};
        device_->GetRaytracingAccelerationStructurePrebuildInfo(&tlasInputs, &tlasInfo);

        const UINT64 a = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BYTE_ALIGNMENT;
        blas_ = CreateBuffer(Align(blasInfo.ResultDataMaxSizeInBytes, a), D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE, L"FixtureRtBlas");
        tlas_ = CreateBuffer(Align(tlasInfo.ResultDataMaxSizeInBytes, a), D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE, L"FixtureRtTlas");
        blasScratch_ = CreateBuffer(Align(blasInfo.ScratchDataSizeInBytes, a), D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, L"FixtureRtBlasScratch");
        tlasScratch_ = CreateBuffer(Align(tlasInfo.ScratchDataSizeInBytes, a), D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, L"FixtureRtTlasScratch");

        for (auto& i : inst) i.AccelerationStructure = blas_->GetGPUVirtualAddress();
        instanceDescs_ = CreateBuffer(sizeof(inst), D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ, L"FixtureRtInstanceDescs");
        Upload(instanceDescs_.Get(), inst, sizeof(inst));
        tlasInputs.InstanceDescs = instanceDescs_->GetGPUVirtualAddress();

        blasBuild_ = {};
        blasBuild_.Inputs = blasInputs;
        blasBuild_.DestAccelerationStructureData = blas_->GetGPUVirtualAddress();
        blasBuild_.ScratchAccelerationStructureData = blasScratch_->GetGPUVirtualAddress();
        tlasBuild_ = {};
        tlasBuild_.Inputs = tlasInputs;
        tlasBuild_.DestAccelerationStructureData = tlas_->GetGPUVirtualAddress();
        tlasBuild_.ScratchAccelerationStructureData = tlasScratch_->GetGPUVirtualAddress();
    }

    ComPtr<ID3D12RootSignature> SerializeAndCreate(const D3D12_ROOT_SIGNATURE_DESC& desc, const wchar_t* name)
    {
        ComPtr<ID3DBlob> blob, err;
        HRESULT hr = D3D12SerializeRootSignature(&desc, D3D_ROOT_SIGNATURE_VERSION_1, &blob, &err);
        if (FAILED(hr) && err) std::fprintf(stderr, "%s\n", static_cast<const char*>(err->GetBufferPointer()));
        Check(hr, "SerializeRootSignature");
        ComPtr<ID3D12RootSignature> rs;
        Check(device_->CreateRootSignature(0, blob->GetBufferPointer(), blob->GetBufferSize(), IID_PPV_ARGS(&rs)), "CreateRootSignature");
        Name(rs.Get(), name);
        return rs;
    }

    void CreateRaytracingPipeline()
    {
        // Global: [0] table { UAV u0 }, [1] root SRV t0 (TLAS).
        D3D12_DESCRIPTOR_RANGE uavRange{D3D12_DESCRIPTOR_RANGE_TYPE_UAV, 1, 0, 0, D3D12_DESCRIPTOR_RANGE_OFFSET_APPEND};
        D3D12_ROOT_PARAMETER gp[2]{};
        gp[0].ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE;
        gp[0].DescriptorTable = {1, &uavRange};
        gp[1].ParameterType = D3D12_ROOT_PARAMETER_TYPE_SRV;
        gp[1].Descriptor = {0, 0};
        D3D12_ROOT_SIGNATURE_DESC grs{};
        grs.NumParameters = 2;
        grs.pParameters = gp;
        globalRootSig_ = SerializeAndCreate(grs, L"FixtureRtGlobalRootSignature");

        // Local (hit group): [0] 4 x 32-bit constants at b0, space1.
        D3D12_ROOT_PARAMETER lp{};
        lp.ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS;
        lp.Constants = {0, 1, 4};
        D3D12_ROOT_SIGNATURE_DESC lrs{};
        lrs.NumParameters = 1;
        lrs.pParameters = &lp;
        lrs.Flags = D3D12_ROOT_SIGNATURE_FLAG_LOCAL_ROOT_SIGNATURE;
        hitLocalRootSig_ = SerializeAndCreate(lrs, L"FixtureRtHitLocalRootSignature");

        std::vector<char> lib = ReadFile(ExeDir() + L"\\rt.cso");
        D3D12_EXPORT_DESC exports[3] = {{L"RayGen", nullptr, D3D12_EXPORT_FLAG_NONE}, {L"Miss", nullptr, D3D12_EXPORT_FLAG_NONE}, {L"ClosestHit", nullptr, D3D12_EXPORT_FLAG_NONE}};
        D3D12_DXIL_LIBRARY_DESC libDesc{{lib.data(), lib.size()}, 3, exports};
        D3D12_HIT_GROUP_DESC hitGroup{L"HitGroup", D3D12_HIT_GROUP_TYPE_TRIANGLES, nullptr, L"ClosestHit", nullptr};
        D3D12_RAYTRACING_SHADER_CONFIG shaderConfig{16, 8}; // payload float4, triangle barycentrics
        D3D12_RAYTRACING_PIPELINE_CONFIG pipelineConfig{1};
        D3D12_LOCAL_ROOT_SIGNATURE localRs{hitLocalRootSig_.Get()};
        D3D12_GLOBAL_ROOT_SIGNATURE globalRs{globalRootSig_.Get()};

        D3D12_STATE_SUBOBJECT sub[7]{};
        sub[0] = {D3D12_STATE_SUBOBJECT_TYPE_DXIL_LIBRARY, &libDesc};
        sub[1] = {D3D12_STATE_SUBOBJECT_TYPE_HIT_GROUP, &hitGroup};
        sub[2] = {D3D12_STATE_SUBOBJECT_TYPE_RAYTRACING_SHADER_CONFIG, &shaderConfig};
        sub[3] = {D3D12_STATE_SUBOBJECT_TYPE_LOCAL_ROOT_SIGNATURE, &localRs};
        const wchar_t* hitExports[1] = {L"HitGroup"};
        D3D12_SUBOBJECT_TO_EXPORTS_ASSOCIATION assoc{&sub[3], 1, hitExports};
        sub[4] = {D3D12_STATE_SUBOBJECT_TYPE_SUBOBJECT_TO_EXPORTS_ASSOCIATION, &assoc};
        sub[5] = {D3D12_STATE_SUBOBJECT_TYPE_GLOBAL_ROOT_SIGNATURE, &globalRs};
        sub[6] = {D3D12_STATE_SUBOBJECT_TYPE_RAYTRACING_PIPELINE_CONFIG, &pipelineConfig};
        D3D12_STATE_OBJECT_DESC sod{D3D12_STATE_OBJECT_TYPE_RAYTRACING_PIPELINE, 7, sub};
        Check(device_->CreateStateObject(&sod, IID_PPV_ARGS(&stateObject_)), "CreateStateObject (raytracing)");
        Name(stateObject_.Get(), L"FixtureRtStateObject");
    }

    void CreateShaderTable()
    {
        ComPtr<ID3D12StateObjectProperties> props;
        Check(stateObject_.As(&props), "ID3D12StateObjectProperties");
        std::vector<uint8_t> table(kShaderTableSize, 0);
        auto put = [&](UINT64 offset, const wchar_t* exportName) {
            void* id = props->GetShaderIdentifier(exportName);
            if (!id) throw std::runtime_error("GetShaderIdentifier returned null");
            std::memcpy(table.data() + offset, id, D3D12_SHADER_IDENTIFIER_SIZE_IN_BYTES);
        };
        put(kRayGenOffset, L"RayGen");
        put(kMissOffset, L"Miss");
        const float red[4] = {1.0f, 0.0f, 0.0f, 1.0f};
        const float green[4] = {0.0f, 1.0f, 0.0f, 1.0f};
        put(kHitOffset, L"HitGroup");
        std::memcpy(table.data() + kHitOffset + 32, red, sizeof(red));
        put(kHitOffset + kHitStride, L"HitGroup");
        std::memcpy(table.data() + kHitOffset + kHitStride + 32, green, sizeof(green));
        shaderTable_ = CreateBuffer(kShaderTableSize, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ, L"FixtureRtShaderTable");
        Upload(shaderTable_.Get(), table.data(), table.size());
    }

    void CreateWorkGraph()
    {
        D3D12_ROOT_PARAMETER p{};
        p.ParameterType = D3D12_ROOT_PARAMETER_TYPE_UAV;
        p.Descriptor = {0, 0};
        D3D12_ROOT_SIGNATURE_DESC rs{};
        rs.NumParameters = 1;
        rs.pParameters = &p;
        wgRootSig_ = SerializeAndCreate(rs, L"FixtureWgRootSignature");

        std::vector<char> lib = ReadFile(ExeDir() + L"\\wg.cso");
        D3D12_DXIL_LIBRARY_DESC libDesc{{lib.data(), lib.size()}, 0, nullptr};
        D3D12_WORK_GRAPH_DESC wg{};
        wg.ProgramName = L"FixtureWorkGraph";
        wg.Flags = D3D12_WORK_GRAPH_FLAG_INCLUDE_ALL_AVAILABLE_NODES;
        D3D12_GLOBAL_ROOT_SIGNATURE globalRs{wgRootSig_.Get()};
        D3D12_STATE_SUBOBJECT sub[3]{};
        sub[0] = {D3D12_STATE_SUBOBJECT_TYPE_DXIL_LIBRARY, &libDesc};
        sub[1] = {D3D12_STATE_SUBOBJECT_TYPE_WORK_GRAPH, &wg};
        sub[2] = {D3D12_STATE_SUBOBJECT_TYPE_GLOBAL_ROOT_SIGNATURE, &globalRs};
        D3D12_STATE_OBJECT_DESC sod{D3D12_STATE_OBJECT_TYPE_EXECUTABLE, 3, sub};
        Check(device_->CreateStateObject(&sod, IID_PPV_ARGS(&wgStateObject_)), "CreateStateObject (work graph)");
        Name(wgStateObject_.Get(), L"FixtureWgStateObject");

        ComPtr<ID3D12StateObjectProperties1> props;
        Check(wgStateObject_.As(&props), "ID3D12StateObjectProperties1");
        wgProgram_ = props->GetProgramIdentifier(L"FixtureWorkGraph");
        ComPtr<ID3D12WorkGraphProperties> wgProps;
        Check(wgStateObject_.As(&wgProps), "ID3D12WorkGraphProperties");
        UINT index = wgProps->GetWorkGraphIndex(L"FixtureWorkGraph");
        D3D12_WORK_GRAPH_MEMORY_REQUIREMENTS mem{};
        wgProps->GetWorkGraphMemoryRequirements(index, &mem);
        wgBackingSize_ = Align(mem.MaxSizeInBytes > 0 ? mem.MaxSizeInBytes : 256, 256);
        wgBacking_ = CreateBuffer(wgBackingSize_, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, L"FixtureWgBackingMemory");
        wgOut_ = CreateBuffer(kWorkGraphElements * sizeof(uint32_t), D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, L"FixtureWgOut");
    }

    static void Upload(ID3D12Resource* r, const void* data, size_t size)
    {
        void* mapped = nullptr;
        D3D12_RANGE none{0, 0};
        Check(r->Map(0, &none, &mapped), "Map");
        std::memcpy(mapped, data, size);
        r->Unmap(0, nullptr);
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

    bool workGraph_ = false;
    ComPtr<ID3D12Device5> device_;
    ComPtr<ID3D12CommandQueue> queue_;
    ComPtr<IDXGISwapChain3> swapChain_;
    ComPtr<ID3D12Resource> backBuffers_[kBackBufferCount];
    ComPtr<ID3D12DescriptorHeap> srvUavHeap_;
    ComPtr<ID3D12Resource> output_, vertexBuffer_, indexBuffer_, blas_, tlas_, blasScratch_, tlasScratch_, instanceDescs_, shaderTable_;
    D3D12_RAYTRACING_GEOMETRY_DESC geometry_{};
    D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC blasBuild_{}, tlasBuild_{};
    ComPtr<ID3D12RootSignature> globalRootSig_, hitLocalRootSig_, wgRootSig_;
    ComPtr<ID3D12StateObject> stateObject_, wgStateObject_;
    D3D12_PROGRAM_IDENTIFIER wgProgram_{};
    ComPtr<ID3D12Resource> wgBacking_, wgOut_;
    UINT64 wgBackingSize_ = 0;
    ComPtr<ID3D12CommandAllocator> allocator_;
    ComPtr<ID3D12GraphicsCommandList4> list_;
    ComPtr<ID3D12GraphicsCommandList10> list10_;
    ComPtr<ID3D12Fence> fence_;
    HANDLE fenceEvent_ = nullptr;
    UINT64 fenceValue_ = 0;
};
} // namespace

int wmain(int argc, wchar_t** argv)
{
    try
    {
        Options opt = ParseOptions(argc, argv);
        if (opt.caps)
        {
            ComPtr<IDXGIFactory6> factory;
            auto device = CreateDevice(factory);
            std::printf("raytracingTier=%d workGraphsTier=%d\n", static_cast<int>(RaytracingTier(device.Get())), static_cast<int>(WorkGraphsTier(device.Get())));
            return 0;
        }

        WNDCLASSEXW wc{sizeof(wc)};
        wc.lpfnWndProc = WndProc;
        wc.hInstance = GetModuleHandleW(nullptr);
        wc.hCursor = LoadCursorW(nullptr, MAKEINTRESOURCEW(32512)) /* IDC_ARROW */;
        wc.lpszClassName = L"PixCliD3D12RtFixture";
        RegisterClassExW(&wc);
        RECT r{0, 0, static_cast<LONG>(kWidth), static_cast<LONG>(kHeight)};
        AdjustWindowRect(&r, WS_OVERLAPPEDWINDOW, FALSE);
        HWND hwnd = CreateWindowExW(0, wc.lpszClassName, L"pix-cli D3D12 RT fixture", WS_OVERLAPPEDWINDOW,
                                    CW_USEDEFAULT, CW_USEDEFAULT, r.right - r.left, r.bottom - r.top,
                                    nullptr, nullptr, wc.hInstance, nullptr);
        ShowWindow(hwnd, SW_SHOWNOACTIVATE);

        Fixture fixture(hwnd, opt.workGraph);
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
            if ((opt.frames > 0 && frame >= opt.frames) || (opt.seconds > 0 && elapsed >= opt.seconds)) break;
        }
        std::fprintf(stderr, "d3d12-rt-fixture: rendered %lld frames\n", frame);
        return 0;
    }
    catch (const std::exception& e)
    {
        std::fprintf(stderr, "d3d12-rt-fixture: %s\n", e.what());
        return 1;
    }
}
