// pix-cli deterministic D3D12 fixture.
//
// Renders the same frame every time so captures have exact expected answers (see README.md):
//   Frame
//     ComputePass       Dispatch(1,1,1): FixtureComputeOut[i] = i * 2, i in [0, 64)
//     OffscreenPass     clear FixtureOffscreenRT to (0.1,0.2,0.3,1), clear FixtureDepth to 1.0,
//                       draw one textured triangle (checker * tint) at depth 0.5
//     PresentCopy       copy FixtureOffscreenRT to the back buffer
//   Present
//
// Usage: d3d12-fixture.exe [--frames N] [--seconds S] [--debug-layer]
//   (or environment FIXTURE_FRAMES / FIXTURE_SECONDS / FIXTURE_DEBUG_LAYER=1)
//   No limits: run until the window is closed.

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d12.h>
#include <dxgi1_6.h>
#include <d3dcompiler.h>
#include <wrl/client.h>

#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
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
constexpr UINT kTexSize = 64;
constexpr UINT kComputeElements = 64;
constexpr DXGI_FORMAT kColorFormat = DXGI_FORMAT_R8G8B8A8_UNORM;
constexpr DXGI_FORMAT kDepthFormat = DXGI_FORMAT_D32_FLOAT;
constexpr float kClearColor[4] = {0.1f, 0.2f, 0.3f, 1.0f};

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

// GPU and CPU markers. With WinPixEventRuntime they are proper PIX events; without it the GPU
// markers still use the D3D12 BeginEvent unicode convention PIX understands.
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

struct CpuScope
{
    explicit CpuScope(const char* name)
    {
#if FIXTURE_USE_PIX
        PIXBeginEvent(PIX_COLOR_INDEX(7), name);
#else
        (void)name;
#endif
    }
    ~CpuScope()
    {
#if FIXTURE_USE_PIX
        PIXEndEvent();
#endif
    }
};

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

D3D12_RESOURCE_DESC Tex2DDesc(UINT w, UINT h, DXGI_FORMAT fmt, D3D12_RESOURCE_FLAGS flags)
{
    D3D12_RESOURCE_DESC d{};
    d.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
    d.Width = w;
    d.Height = h;
    d.DepthOrArraySize = 1;
    d.MipLevels = 1;
    d.Format = fmt;
    d.SampleDesc.Count = 1;
    d.Flags = flags;
    return d;
}

std::wstring ExeDir()
{
    wchar_t path[MAX_PATH];
    GetModuleFileNameW(nullptr, path, MAX_PATH);
    std::wstring s(path);
    return s.substr(0, s.find_last_of(L"\\/"));
}

ComPtr<ID3DBlob> Compile(const std::wstring& file, const char* entry, const char* target)
{
    ComPtr<ID3DBlob> code, errors;
    UINT flags = D3DCOMPILE_DEBUG | D3DCOMPILE_SKIP_OPTIMIZATION | D3DCOMPILE_ENABLE_STRICTNESS;
    HRESULT hr = D3DCompileFromFile(file.c_str(), nullptr, D3D_COMPILE_STANDARD_FILE_INCLUDE, entry, target, flags, 0, &code, &errors);
    if (FAILED(hr))
    {
        if (errors) std::fprintf(stderr, "%s\n", static_cast<const char*>(errors->GetBufferPointer()));
        Check(hr, entry);
    }
    return code;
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
    bool debugLayer = false;
};

Options ParseOptions(int argc, wchar_t** argv)
{
    Options o;
    // Environment fallbacks: pixtool's `launch --command-line=` rejects values starting with "--",
    // so captures use `--setenv=FIXTURE_SECONDS=N` / `FIXTURE_FRAMES=N` instead.
    wchar_t buf[64];
    if (GetEnvironmentVariableW(L"FIXTURE_FRAMES", buf, 64) > 0) o.frames = _wtoll(buf);
    if (GetEnvironmentVariableW(L"FIXTURE_SECONDS", buf, 64) > 0) o.seconds = _wtof(buf);
    if (GetEnvironmentVariableW(L"FIXTURE_DEBUG_LAYER", buf, 64) > 0 && buf[0] == L'1') o.debugLayer = true;
    for (int i = 1; i < argc; ++i)
    {
        std::wstring a = argv[i];
        if (a == L"--frames" && i + 1 < argc) o.frames = _wtoll(argv[++i]);
        else if (a == L"--seconds" && i + 1 < argc) o.seconds = _wtof(argv[++i]);
        else if (a == L"--debug-layer") o.debugLayer = true;
        else throw std::runtime_error("unknown argument");
    }
    return o;
}

class Fixture
{
public:
    explicit Fixture(HWND hwnd, bool debugLayer) { Init(hwnd, debugLayer); }

    ~Fixture() { WaitForGpu(); CloseHandle(fenceEvent_); }

    void RenderFrame()
    {
        CpuScope cpuFrame("CpuFrame");
        Check(allocator_->Reset(), "allocator Reset");
        Check(list_->Reset(allocator_.Get(), nullptr), "list Reset");
        ID3D12GraphicsCommandList* cl = list_.Get();

        GpuBegin(cl, "Frame", 0);

        ID3D12DescriptorHeap* heaps[] = {srvUavHeap_.Get()};
        cl->SetDescriptorHeaps(1, heaps);

        {
            CpuScope s("RecordComputePass");
            GpuBegin(cl, "ComputePass", 1);
            cl->SetComputeRootSignature(rootSig_.Get());
            cl->SetPipelineState(computePso_.Get());
            cl->SetComputeRootDescriptorTable(2, GpuHandle(srvUavHeap_.Get(), 1));
            cl->SetComputeRoot32BitConstant(3, 2u, 0);
            cl->Dispatch(1, 1, 1);
            D3D12_RESOURCE_BARRIER uav{};
            uav.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV;
            uav.UAV.pResource = computeOut_.Get();
            cl->ResourceBarrier(1, &uav);
            GpuEnd(cl);
        }

        {
            CpuScope s("RecordOffscreenPass");
            GpuBegin(cl, "OffscreenPass", 2);
            D3D12_CPU_DESCRIPTOR_HANDLE rtv = CpuHandle(rtvHeap_.Get(), kBackBufferCount, rtvStride_);
            D3D12_CPU_DESCRIPTOR_HANDLE dsv = dsvHeap_->GetCPUDescriptorHandleForHeapStart();
            cl->ClearRenderTargetView(rtv, kClearColor, 0, nullptr);
            cl->ClearDepthStencilView(dsv, D3D12_CLEAR_FLAG_DEPTH, 1.0f, 0, 0, nullptr);
            cl->OMSetRenderTargets(1, &rtv, FALSE, &dsv);
            D3D12_VIEWPORT vp{0, 0, static_cast<float>(kWidth), static_cast<float>(kHeight), 0, 1};
            D3D12_RECT sc{0, 0, static_cast<LONG>(kWidth), static_cast<LONG>(kHeight)};
            cl->RSSetViewports(1, &vp);
            cl->RSSetScissorRects(1, &sc);
            cl->SetGraphicsRootSignature(rootSig_.Get());
            cl->SetPipelineState(graphicsPso_.Get());
            cl->SetGraphicsRootConstantBufferView(0, constants_->GetGPUVirtualAddress());
            cl->SetGraphicsRootDescriptorTable(1, GpuHandle(srvUavHeap_.Get(), 0));
            cl->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            cl->IASetVertexBuffers(0, 1, &vbView_);
            cl->DrawInstanced(3, 1, 0, 0);
            GpuEnd(cl);
        }

        {
            CpuScope s("RecordPresentCopy");
            GpuBegin(cl, "PresentCopy", 3);
            UINT bb = swapChain_->GetCurrentBackBufferIndex();
            D3D12_RESOURCE_BARRIER pre[] = {
                Transition(offscreen_.Get(), D3D12_RESOURCE_STATE_RENDER_TARGET, D3D12_RESOURCE_STATE_COPY_SOURCE),
                Transition(backBuffers_[bb].Get(), D3D12_RESOURCE_STATE_PRESENT, D3D12_RESOURCE_STATE_COPY_DEST),
            };
            cl->ResourceBarrier(2, pre);
            cl->CopyResource(backBuffers_[bb].Get(), offscreen_.Get());
            D3D12_RESOURCE_BARRIER post[] = {
                Transition(offscreen_.Get(), D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_RENDER_TARGET),
                Transition(backBuffers_[bb].Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_PRESENT),
            };
            cl->ResourceBarrier(2, post);
            GpuEnd(cl);
        }

        GpuEnd(cl); // Frame
        Check(list_->Close(), "list Close");

        ID3D12CommandList* lists[] = {cl};
        queue_->ExecuteCommandLists(1, lists);
        {
            CpuScope s("Present");
            Check(swapChain_->Present(1, 0), "Present");
        }
        WaitForGpu();
    }

private:
    void Init(HWND hwnd, bool debugLayer)
    {
        UINT factoryFlags = 0;
        if (debugLayer)
        {
            ComPtr<ID3D12Debug> debug;
            if (SUCCEEDED(D3D12GetDebugInterface(IID_PPV_ARGS(&debug)))) debug->EnableDebugLayer();
            factoryFlags |= DXGI_CREATE_FACTORY_DEBUG;
        }
        ComPtr<IDXGIFactory6> factory;
        Check(CreateDXGIFactory2(factoryFlags, IID_PPV_ARGS(&factory)), "CreateDXGIFactory2");
        ComPtr<IDXGIAdapter1> adapter;
        Check(factory->EnumAdapterByGpuPreference(0, DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE, IID_PPV_ARGS(&adapter)), "EnumAdapterByGpuPreference");
        Check(D3D12CreateDevice(adapter.Get(), D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&device_)), "D3D12CreateDevice");
        Name(device_.Get(), L"FixtureDevice");

        D3D12_COMMAND_QUEUE_DESC qd{};
        qd.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
        Check(device_->CreateCommandQueue(&qd, IID_PPV_ARGS(&queue_)), "CreateCommandQueue");
        Name(queue_.Get(), L"FixtureDirectQueue");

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

        CreateHeaps();
        CreateTargets();
        CreatePipelines();

        Check(device_->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&allocator_)), "CreateCommandAllocator");
        Name(allocator_.Get(), L"FixtureAllocator");
        Check(device_->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, allocator_.Get(), nullptr, IID_PPV_ARGS(&list_)), "CreateCommandList");
        Name(list_.Get(), L"FixtureCommandList");

        Check(device_->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&fence_)), "CreateFence");
        Name(fence_.Get(), L"FixtureFence");
        fenceEvent_ = CreateEventW(nullptr, FALSE, FALSE, nullptr);

        CreateResourcesAndUpload(); // records on list_, executes, waits
    }

    void CreateHeaps()
    {
        D3D12_DESCRIPTOR_HEAP_DESC rd{};
        rd.Type = D3D12_DESCRIPTOR_HEAP_TYPE_RTV;
        rd.NumDescriptors = kBackBufferCount + 1;
        Check(device_->CreateDescriptorHeap(&rd, IID_PPV_ARGS(&rtvHeap_)), "rtv heap");
        Name(rtvHeap_.Get(), L"FixtureRtvHeap");
        rtvStride_ = device_->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_RTV);

        D3D12_DESCRIPTOR_HEAP_DESC dd{};
        dd.Type = D3D12_DESCRIPTOR_HEAP_TYPE_DSV;
        dd.NumDescriptors = 1;
        Check(device_->CreateDescriptorHeap(&dd, IID_PPV_ARGS(&dsvHeap_)), "dsv heap");
        Name(dsvHeap_.Get(), L"FixtureDsvHeap");

        D3D12_DESCRIPTOR_HEAP_DESC sd{};
        sd.Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
        sd.NumDescriptors = 2; // [0] SRV FixtureCheckerTex, [1] UAV FixtureComputeOut
        sd.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
        Check(device_->CreateDescriptorHeap(&sd, IID_PPV_ARGS(&srvUavHeap_)), "srv/uav heap");
        Name(srvUavHeap_.Get(), L"FixtureSrvUavHeap");
        srvStride_ = device_->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
    }

    void CreateTargets()
    {
        for (UINT i = 0; i < kBackBufferCount; ++i)
        {
            Check(swapChain_->GetBuffer(i, IID_PPV_ARGS(&backBuffers_[i])), "GetBuffer");
            std::wstring n = L"FixtureBackBuffer" + std::to_wstring(i);
            Name(backBuffers_[i].Get(), n.c_str());
            device_->CreateRenderTargetView(backBuffers_[i].Get(), nullptr, CpuHandle(rtvHeap_.Get(), i, rtvStride_));
        }

        auto defaultHeap = HeapProps(D3D12_HEAP_TYPE_DEFAULT);
        D3D12_CLEAR_VALUE cc{};
        cc.Format = kColorFormat;
        std::memcpy(cc.Color, kClearColor, sizeof(kClearColor));
        auto rtDesc = Tex2DDesc(kWidth, kHeight, kColorFormat, D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET);
        Check(device_->CreateCommittedResource(&defaultHeap, D3D12_HEAP_FLAG_NONE, &rtDesc, D3D12_RESOURCE_STATE_RENDER_TARGET, &cc, IID_PPV_ARGS(&offscreen_)), "offscreen");
        Name(offscreen_.Get(), L"FixtureOffscreenRT");
        device_->CreateRenderTargetView(offscreen_.Get(), nullptr, CpuHandle(rtvHeap_.Get(), kBackBufferCount, rtvStride_));

        D3D12_CLEAR_VALUE dc{};
        dc.Format = kDepthFormat;
        dc.DepthStencil.Depth = 1.0f;
        auto dsDesc = Tex2DDesc(kWidth, kHeight, kDepthFormat, D3D12_RESOURCE_FLAG_ALLOW_DEPTH_STENCIL);
        Check(device_->CreateCommittedResource(&defaultHeap, D3D12_HEAP_FLAG_NONE, &dsDesc, D3D12_RESOURCE_STATE_DEPTH_WRITE, &dc, IID_PPV_ARGS(&depth_)), "depth");
        Name(depth_.Get(), L"FixtureDepth");
        device_->CreateDepthStencilView(depth_.Get(), nullptr, dsvHeap_->GetCPUDescriptorHandleForHeapStart());
    }

    void CreatePipelines()
    {
        D3D12_DESCRIPTOR_RANGE srvRange{D3D12_DESCRIPTOR_RANGE_TYPE_SRV, 1, 0, 0, D3D12_DESCRIPTOR_RANGE_OFFSET_APPEND};
        D3D12_DESCRIPTOR_RANGE uavRange{D3D12_DESCRIPTOR_RANGE_TYPE_UAV, 1, 0, 0, D3D12_DESCRIPTOR_RANGE_OFFSET_APPEND};
        D3D12_ROOT_PARAMETER params[4]{};
        params[0].ParameterType = D3D12_ROOT_PARAMETER_TYPE_CBV;
        params[0].Descriptor = {0, 0};
        params[0].ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
        params[1].ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE;
        params[1].DescriptorTable = {1, &srvRange};
        params[1].ShaderVisibility = D3D12_SHADER_VISIBILITY_PIXEL;
        params[2].ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE;
        params[2].DescriptorTable = {1, &uavRange};
        params[2].ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
        params[3].ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS;
        params[3].Constants = {1, 0, 1};
        params[3].ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;

        D3D12_STATIC_SAMPLER_DESC sampler{};
        sampler.Filter = D3D12_FILTER_MIN_MAG_MIP_POINT;
        sampler.AddressU = sampler.AddressV = sampler.AddressW = D3D12_TEXTURE_ADDRESS_MODE_CLAMP;
        sampler.MaxLOD = D3D12_FLOAT32_MAX;
        sampler.ShaderRegister = 0;
        sampler.ShaderVisibility = D3D12_SHADER_VISIBILITY_PIXEL;

        D3D12_ROOT_SIGNATURE_DESC rsd{};
        rsd.NumParameters = 4;
        rsd.pParameters = params;
        rsd.NumStaticSamplers = 1;
        rsd.pStaticSamplers = &sampler;
        rsd.Flags = D3D12_ROOT_SIGNATURE_FLAG_ALLOW_INPUT_ASSEMBLER_INPUT_LAYOUT;
        ComPtr<ID3DBlob> blob, err;
        Check(D3D12SerializeRootSignature(&rsd, D3D_ROOT_SIGNATURE_VERSION_1, &blob, &err), "SerializeRootSignature");
        Check(device_->CreateRootSignature(0, blob->GetBufferPointer(), blob->GetBufferSize(), IID_PPV_ARGS(&rootSig_)), "CreateRootSignature");
        Name(rootSig_.Get(), L"FixtureRootSignature");

        std::wstring hlsl = ExeDir() + L"\\fixture.hlsl";
        auto vs = Compile(hlsl, "VSMain", "vs_5_1");
        auto ps = Compile(hlsl, "PSMain", "ps_5_1");
        auto cs = Compile(hlsl, "CSMain", "cs_5_1");

        D3D12_INPUT_ELEMENT_DESC layout[] = {
            {"POSITION", 0, DXGI_FORMAT_R32G32B32_FLOAT, 0, 0, D3D12_INPUT_CLASSIFICATION_PER_VERTEX_DATA, 0},
            {"TEXCOORD", 0, DXGI_FORMAT_R32G32_FLOAT, 0, 12, D3D12_INPUT_CLASSIFICATION_PER_VERTEX_DATA, 0},
        };
        D3D12_GRAPHICS_PIPELINE_STATE_DESC gd{};
        gd.pRootSignature = rootSig_.Get();
        gd.VS = {vs->GetBufferPointer(), vs->GetBufferSize()};
        gd.PS = {ps->GetBufferPointer(), ps->GetBufferSize()};
        gd.InputLayout = {layout, 2};
        gd.PrimitiveTopologyType = D3D12_PRIMITIVE_TOPOLOGY_TYPE_TRIANGLE;
        gd.RasterizerState.FillMode = D3D12_FILL_MODE_SOLID;
        gd.RasterizerState.CullMode = D3D12_CULL_MODE_NONE;
        gd.RasterizerState.DepthClipEnable = TRUE;
        gd.BlendState.RenderTarget[0].RenderTargetWriteMask = D3D12_COLOR_WRITE_ENABLE_ALL;
        gd.DepthStencilState.DepthEnable = TRUE;
        gd.DepthStencilState.DepthWriteMask = D3D12_DEPTH_WRITE_MASK_ALL;
        gd.DepthStencilState.DepthFunc = D3D12_COMPARISON_FUNC_LESS;
        gd.SampleMask = UINT_MAX;
        gd.NumRenderTargets = 1;
        gd.RTVFormats[0] = kColorFormat;
        gd.DSVFormat = kDepthFormat;
        gd.SampleDesc.Count = 1;
        Check(device_->CreateGraphicsPipelineState(&gd, IID_PPV_ARGS(&graphicsPso_)), "graphics PSO");
        Name(graphicsPso_.Get(), L"FixtureTrianglePSO");

        D3D12_COMPUTE_PIPELINE_STATE_DESC cd{};
        cd.pRootSignature = rootSig_.Get();
        cd.CS = {cs->GetBufferPointer(), cs->GetBufferSize()};
        Check(device_->CreateComputePipelineState(&cd, IID_PPV_ARGS(&computePso_)), "compute PSO");
        Name(computePso_.Get(), L"FixtureComputePSO");
    }

    void CreateResourcesAndUpload()
    {
        auto uploadHeap = HeapProps(D3D12_HEAP_TYPE_UPLOAD);
        auto defaultHeap = HeapProps(D3D12_HEAP_TYPE_DEFAULT);

        // Vertex buffer (upload heap, persistent).
        struct Vertex { float x, y, z, u, v; };
        const Vertex verts[3] = {
            {-0.5f, -0.5f, 0.5f, 0.0f, 1.0f},
            { 0.0f,  0.5f, 0.5f, 0.5f, 0.0f},
            { 0.5f, -0.5f, 0.5f, 1.0f, 1.0f},
        };
        auto vbDesc = BufferDesc(sizeof(verts));
        Check(device_->CreateCommittedResource(&uploadHeap, D3D12_HEAP_FLAG_NONE, &vbDesc, D3D12_RESOURCE_STATE_GENERIC_READ, nullptr, IID_PPV_ARGS(&vertexBuffer_)), "vb");
        Name(vertexBuffer_.Get(), L"FixtureTriangleVB");
        Upload(vertexBuffer_.Get(), verts, sizeof(verts));
        vbView_ = {vertexBuffer_->GetGPUVirtualAddress(), sizeof(verts), sizeof(Vertex)};

        // Constant buffer (upload heap, 256 bytes).
        const float cb[64] = {1.0f, 0.5f, 0.25f, 1.0f, 0.0f, 0.0f, 0.0f, 0.0f};
        auto cbDesc = BufferDesc(256);
        Check(device_->CreateCommittedResource(&uploadHeap, D3D12_HEAP_FLAG_NONE, &cbDesc, D3D12_RESOURCE_STATE_GENERIC_READ, nullptr, IID_PPV_ARGS(&constants_)), "cb");
        Name(constants_.Get(), L"FixtureConstants");
        Upload(constants_.Get(), cb, sizeof(cb));

        // Compute output buffer.
        auto uavDesc = BufferDesc(kComputeElements * sizeof(uint32_t), D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
        Check(device_->CreateCommittedResource(&defaultHeap, D3D12_HEAP_FLAG_NONE, &uavDesc, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, nullptr, IID_PPV_ARGS(&computeOut_)), "uav buffer");
        Name(computeOut_.Get(), L"FixtureComputeOut");
        D3D12_UNORDERED_ACCESS_VIEW_DESC uv{};
        uv.Format = DXGI_FORMAT_UNKNOWN;
        uv.ViewDimension = D3D12_UAV_DIMENSION_BUFFER;
        uv.Buffer.NumElements = kComputeElements;
        uv.Buffer.StructureByteStride = sizeof(uint32_t);
        device_->CreateUnorderedAccessView(computeOut_.Get(), nullptr, &uv, CpuHandle(srvUavHeap_.Get(), 1, srvStride_));

        // Checker texture: 8x8 texel cells, white where (cx + cy) is even, else opaque blue.
        auto texDesc = Tex2DDesc(kTexSize, kTexSize, kColorFormat, D3D12_RESOURCE_FLAG_NONE);
        Check(device_->CreateCommittedResource(&defaultHeap, D3D12_HEAP_FLAG_NONE, &texDesc, D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&checker_)), "checker");
        Name(checker_.Get(), L"FixtureCheckerTex");
        D3D12_SHADER_RESOURCE_VIEW_DESC sv{};
        sv.Format = kColorFormat;
        sv.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
        sv.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
        sv.Texture2D.MipLevels = 1;
        device_->CreateShaderResourceView(checker_.Get(), &sv, CpuHandle(srvUavHeap_.Get(), 0, srvStride_));

        D3D12_PLACED_SUBRESOURCE_FOOTPRINT fp{};
        UINT64 total = 0;
        device_->GetCopyableFootprints(&texDesc, 0, 1, 0, &fp, nullptr, nullptr, &total);
        auto stagingDesc = BufferDesc(total);
        ComPtr<ID3D12Resource> staging;
        Check(device_->CreateCommittedResource(&uploadHeap, D3D12_HEAP_FLAG_NONE, &stagingDesc, D3D12_RESOURCE_STATE_GENERIC_READ, nullptr, IID_PPV_ARGS(&staging)), "staging");
        Name(staging.Get(), L"FixtureCheckerUpload");
        std::vector<uint8_t> texels(static_cast<size_t>(total), 0);
        for (UINT y = 0; y < kTexSize; ++y)
        {
            for (UINT x = 0; x < kTexSize; ++x)
            {
                bool white = ((x / 8) + (y / 8)) % 2 == 0;
                uint8_t* p = texels.data() + fp.Offset + static_cast<size_t>(y) * fp.Footprint.RowPitch + x * 4;
                p[0] = white ? 255 : 0;
                p[1] = white ? 255 : 0;
                p[2] = 255;
                p[3] = 255;
            }
        }
        Upload(staging.Get(), texels.data(), texels.size());

        GpuBegin(list_.Get(), "InitUpload", 4);
        D3D12_TEXTURE_COPY_LOCATION dst{checker_.Get(), D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX, {}};
        dst.SubresourceIndex = 0;
        D3D12_TEXTURE_COPY_LOCATION src{staging.Get(), D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT, {}};
        src.PlacedFootprint = fp;
        list_->CopyTextureRegion(&dst, 0, 0, 0, &src, nullptr);
        auto toSrv = Transition(checker_.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE);
        list_->ResourceBarrier(1, &toSrv);
        GpuEnd(list_.Get());
        Check(list_->Close(), "init Close");
        ID3D12CommandList* lists[] = {list_.Get()};
        queue_->ExecuteCommandLists(1, lists);
        WaitForGpu();
    }

    static void Upload(ID3D12Resource* r, const void* data, size_t size)
    {
        void* mapped = nullptr;
        D3D12_RANGE none{0, 0};
        Check(r->Map(0, &none, &mapped), "Map");
        std::memcpy(mapped, data, size);
        r->Unmap(0, nullptr);
    }

    static D3D12_CPU_DESCRIPTOR_HANDLE CpuHandle(ID3D12DescriptorHeap* heap, UINT index, UINT stride)
    {
        auto h = heap->GetCPUDescriptorHandleForHeapStart();
        h.ptr += static_cast<SIZE_T>(index) * stride;
        return h;
    }

    D3D12_GPU_DESCRIPTOR_HANDLE GpuHandle(ID3D12DescriptorHeap* heap, UINT index) const
    {
        auto h = heap->GetGPUDescriptorHandleForHeapStart();
        h.ptr += static_cast<UINT64>(index) * srvStride_;
        return h;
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
    ComPtr<ID3D12Resource> backBuffers_[kBackBufferCount];
    ComPtr<ID3D12DescriptorHeap> rtvHeap_, dsvHeap_, srvUavHeap_;
    UINT rtvStride_ = 0, srvStride_ = 0;
    ComPtr<ID3D12Resource> offscreen_, depth_, vertexBuffer_, constants_, computeOut_, checker_;
    D3D12_VERTEX_BUFFER_VIEW vbView_{};
    ComPtr<ID3D12RootSignature> rootSig_;
    ComPtr<ID3D12PipelineState> graphicsPso_, computePso_;
    ComPtr<ID3D12CommandAllocator> allocator_;
    ComPtr<ID3D12GraphicsCommandList> list_;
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

        WNDCLASSEXW wc{sizeof(wc)};
        wc.lpfnWndProc = WndProc;
        wc.hInstance = GetModuleHandleW(nullptr);
        wc.hCursor = LoadCursorW(nullptr, MAKEINTRESOURCEW(32512)) /* IDC_ARROW */;
        wc.lpszClassName = L"PixCliD3D12Fixture";
        RegisterClassExW(&wc);
        RECT r{0, 0, static_cast<LONG>(kWidth), static_cast<LONG>(kHeight)};
        AdjustWindowRect(&r, WS_OVERLAPPEDWINDOW, FALSE);
        HWND hwnd = CreateWindowExW(0, wc.lpszClassName, L"pix-cli D3D12 fixture", WS_OVERLAPPEDWINDOW,
                                    CW_USEDEFAULT, CW_USEDEFAULT, r.right - r.left, r.bottom - r.top,
                                    nullptr, nullptr, wc.hInstance, nullptr);
        ShowWindow(hwnd, SW_SHOWNOACTIVATE);

        Fixture fixture(hwnd, opt.debugLayer);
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
        std::fprintf(stderr, "d3d12-fixture: rendered %lld frames\n", frame);
        return 0;
    }
    catch (const std::exception& e)
    {
        std::fprintf(stderr, "d3d12-fixture: %s\n", e.what());
        return 1;
    }
}
