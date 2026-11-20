// pix-cli deterministic "modern" D3D12 fixture: SM 6.6 bindless, ExecuteIndirect, two queues with
// fences in both directions, enhanced barriers next to legacy ResourceBarrier, mesh + amplification
// shaders, geometry and tessellation shaders. Every shader is DXIL 6.6 with embedded debug info.
//
// One frame (see README.md for the exact expected values):
//   direct  Signal(ModernFenceDirectToCompute, V)
//   compute Wait(ModernFenceDirectToCompute, V)
//           AsyncComputePass   Dispatch(1,1,1): writes 3 ExecuteIndirect commands + count 2
//           Signal(ModernFenceComputeToDirect, V)
//   direct  Wait(ModernFenceComputeToDirect, V)
//           Frame
//             Clear              ModernRT black, ModernEnhancedTex (0.2, 0.4, 0.6, 1)
//             EnhancedBarriers   Barrier: global + buffer (args, count) + texture (RT -> SHADER_RESOURCE)
//             BindlessPass       4 draws: heap index from a constant, NonUniformResourceIndex, null SRV,
//                                descriptor table indexed with a constant
//             IndirectPass       ExecuteIndirect(max 3, count buffer = 2): root constant + draw
//             MeshPass           DispatchMesh(1,1,1): AS launches 2 mesh groups
//             GeometryShaderPass Draw(1 point): GS with 2 instances
//             TessellationPass   Draw(3-control-point patch): HS + DS, factors 1
//             EnhancedRestore    Barrier: texture SHADER_RESOURCE -> RENDER_TARGET
//             PresentCopy        legacy ResourceBarrier, CopyResource, ResourceBarrier
//           Present, Signal(ModernFrameFence)
//
// Usage: d3d12-modern-fixture.exe [--frames N] [--seconds S] [--caps] [--debug-layer]
//   (or environment FIXTURE_FRAMES / FIXTURE_SECONDS / FIXTURE_DEBUG_LAYER=1)

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d12.h>
#include <d3d12sdklayers.h>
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
constexpr UINT kEnhancedTexSize = 8;

// CBV/SRV/UAV heap layout (shader visible). Unused slots hold null SRVs.
constexpr UINT kHeapSize = 8;
constexpr UINT kHeapEnhancedTex = 3, kHeapRedTex = 5, kHeapGreenTex = 6, kHeapNullSrv = 7;
// Sampler heap: [0] linear wrap, [1] point clamp.
constexpr UINT kSamplerLinearWrap = 0, kSamplerPointClamp = 1;

// ExecuteIndirect: per command one root constant (4 bytes) + D3D12_DRAW_ARGUMENTS (16 bytes).
constexpr UINT kIndirectStride = 20, kIndirectMaxCommands = 3;

const float kBlack[4] = {0.0f, 0.0f, 0.0f, 1.0f};
const float kEnhancedClear[4] = {0.2f, 0.4f, 0.6f, 1.0f};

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

D3D12_HEAP_PROPERTIES HeapProps(D3D12_HEAP_TYPE type)
{
    D3D12_HEAP_PROPERTIES p{};
    p.Type = type;
    return p;
}

D3D12_RESOURCE_DESC1 BufferDesc1(UINT64 size, D3D12_RESOURCE_FLAGS flags)
{
    D3D12_RESOURCE_DESC1 d{};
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

D3D12_RESOURCE_DESC TextureDesc(UINT w, UINT h, D3D12_RESOURCE_FLAGS flags)
{
    D3D12_RESOURCE_DESC d{};
    d.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
    d.Width = w;
    d.Height = h;
    d.DepthOrArraySize = 1;
    d.MipLevels = 1;
    d.Format = kColorFormat;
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

std::vector<char> ReadShader(const wchar_t* entry)
{
    std::wstring path = ExeDir() + L"\\" + entry + L".cso";
    std::ifstream f(path, std::ios::binary);
    if (!f) throw std::runtime_error("cannot read a compiled shader (.cso) next to the exe");
    return std::vector<char>(std::istreambuf_iterator<char>(f), std::istreambuf_iterator<char>());
}

D3D12_SHADER_BYTECODE Bytecode(const std::vector<char>& b) { return {b.data(), b.size()}; }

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
    bool caps = false;
    bool debugLayer = false;
};

Options ParseOptions(int argc, wchar_t** argv)
{
    Options o;
    wchar_t buf[64];
    if (GetEnvironmentVariableW(L"FIXTURE_FRAMES", buf, 64) > 0) o.frames = _wtoll(buf);
    if (GetEnvironmentVariableW(L"FIXTURE_SECONDS", buf, 64) > 0) o.seconds = _wtof(buf);
    if (GetEnvironmentVariableW(L"FIXTURE_DEBUG_LAYER", buf, 64) > 0) o.debugLayer = std::wcscmp(buf, L"1") == 0;
    for (int i = 1; i < argc; ++i)
    {
        std::wstring a = argv[i];
        if (a == L"--frames" && i + 1 < argc) o.frames = _wtoll(argv[++i]);
        else if (a == L"--seconds" && i + 1 < argc) o.seconds = _wtof(argv[++i]);
        else if (a == L"--caps") o.caps = true;
        else if (a == L"--debug-layer") o.debugLayer = true;
        else throw std::runtime_error("unknown argument");
    }
    return o;
}

ComPtr<ID3D12Device> CreateBaseDevice(ComPtr<IDXGIFactory6>& factory, bool debugLayer)
{
    if (debugLayer)
    {
        ComPtr<ID3D12Debug> debug;
        Check(D3D12GetDebugInterface(IID_PPV_ARGS(&debug)), "D3D12GetDebugInterface (install Graphics Tools for --debug-layer)");
        debug->EnableDebugLayer();
    }
    Check(CreateDXGIFactory2(0, IID_PPV_ARGS(&factory)), "CreateDXGIFactory2");
    ComPtr<IDXGIAdapter1> adapter;
    Check(factory->EnumAdapterByGpuPreference(0, DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE, IID_PPV_ARGS(&adapter)), "EnumAdapterByGpuPreference");
    ComPtr<ID3D12Device> device;
    Check(D3D12CreateDevice(adapter.Get(), D3D_FEATURE_LEVEL_12_0, IID_PPV_ARGS(&device)), "D3D12CreateDevice");
    return device;
}

struct Caps
{
    D3D_SHADER_MODEL shaderModel = D3D_SHADER_MODEL_5_1;
    D3D12_RESOURCE_BINDING_TIER bindingTier = D3D12_RESOURCE_BINDING_TIER_1;
    D3D12_MESH_SHADER_TIER meshTier = D3D12_MESH_SHADER_TIER_NOT_SUPPORTED;
    BOOL enhancedBarriers = FALSE;
    bool device10 = false;
};

Caps QueryCaps(ID3D12Device* device)
{
    Caps c;
    D3D12_FEATURE_DATA_SHADER_MODEL sm{D3D_SHADER_MODEL_6_6};
    if (SUCCEEDED(device->CheckFeatureSupport(D3D12_FEATURE_SHADER_MODEL, &sm, sizeof(sm)))) c.shaderModel = sm.HighestShaderModel;
    D3D12_FEATURE_DATA_D3D12_OPTIONS o{};
    if (SUCCEEDED(device->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS, &o, sizeof(o)))) c.bindingTier = o.ResourceBindingTier;
    D3D12_FEATURE_DATA_D3D12_OPTIONS7 o7{};
    if (SUCCEEDED(device->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS7, &o7, sizeof(o7)))) c.meshTier = o7.MeshShaderTier;
    D3D12_FEATURE_DATA_D3D12_OPTIONS12 o12{};
    if (SUCCEEDED(device->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS12, &o12, sizeof(o12)))) c.enhancedBarriers = o12.EnhancedBarriersSupported;
    ComPtr<ID3D12Device10> d10;
    c.device10 = SUCCEEDED(device->QueryInterface(IID_PPV_ARGS(&d10)));
    return c;
}

// Pipeline state stream subobject (same layout as d3dx12's CD3DX12_PIPELINE_STATE_STREAM_SUBOBJECT;
// the alignment padding is intended).
#pragma warning(push)
#pragma warning(disable : 4324)
template <D3D12_PIPELINE_STATE_SUBOBJECT_TYPE T, typename V>
struct alignas(void*) StreamSub
{
    D3D12_PIPELINE_STATE_SUBOBJECT_TYPE type = T;
    V value{};
};

struct MeshStream
{
    StreamSub<D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_ROOT_SIGNATURE, ID3D12RootSignature*> rootSignature;
    StreamSub<D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_AS, D3D12_SHADER_BYTECODE> as;
    StreamSub<D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_MS, D3D12_SHADER_BYTECODE> ms;
    StreamSub<D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_PS, D3D12_SHADER_BYTECODE> ps;
    StreamSub<D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_BLEND, D3D12_BLEND_DESC> blend;
    StreamSub<D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_SAMPLE_MASK, UINT> sampleMask;
    StreamSub<D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_RASTERIZER, D3D12_RASTERIZER_DESC> rasterizer;
    StreamSub<D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_DEPTH_STENCIL, D3D12_DEPTH_STENCIL_DESC> depthStencil;
    StreamSub<D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_RENDER_TARGET_FORMATS, D3D12_RT_FORMAT_ARRAY> rtFormats;
    StreamSub<D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_SAMPLE_DESC, DXGI_SAMPLE_DESC> sampleDesc;
};
#pragma warning(pop)

D3D12_BLEND_DESC OpaqueBlend()
{
    D3D12_BLEND_DESC b{};
    for (auto& rt : b.RenderTarget)
    {
        rt.SrcBlend = rt.SrcBlendAlpha = D3D12_BLEND_ONE;
        rt.DestBlend = rt.DestBlendAlpha = D3D12_BLEND_ZERO;
        rt.BlendOp = rt.BlendOpAlpha = D3D12_BLEND_OP_ADD;
        rt.LogicOp = D3D12_LOGIC_OP_NOOP;
        rt.RenderTargetWriteMask = D3D12_COLOR_WRITE_ENABLE_ALL;
    }
    return b;
}

D3D12_RASTERIZER_DESC NoCullRasterizer()
{
    D3D12_RASTERIZER_DESC r{};
    r.FillMode = D3D12_FILL_MODE_SOLID;
    r.CullMode = D3D12_CULL_MODE_NONE;
    r.DepthClipEnable = TRUE;
    return r;
}

struct RectConstants
{
    UINT rect[4];
    UINT texIndex;
    UINT samplerIndex;
    UINT pad[2];
};

class Fixture
{
public:
    Fixture(HWND hwnd, bool debugLayer) : debugLayer_(debugLayer) { Init(hwnd); }

    ~Fixture()
    {
        WaitForGpu();
        CloseHandle(fenceEvent_);
    }

    void RenderFrame()
    {
        const UINT64 v = ++syncValue_;

        // Direct -> compute: the compute queue may overwrite the indirect arguments.
        Check(direct_->Signal(fenceDirectToCompute_.Get(), v), "Signal (direct)");

        Check(computeAllocator_->Reset(), "compute allocator Reset");
        Check(computeList_->Reset(computeAllocator_.Get(), computePso_.Get()), "compute list Reset");
        {
            ID3D12GraphicsCommandList* cl = computeList_.Get();
            GpuBegin(cl, "AsyncComputePass", 5);
            cl->SetComputeRootSignature(computeRootSig_.Get());
            cl->SetComputeRootUnorderedAccessView(0, indirectArgs_->GetGPUVirtualAddress());
            cl->SetComputeRootUnorderedAccessView(1, indirectCount_->GetGPUVirtualAddress());
            cl->Dispatch(1, 1, 1);
            GpuEnd(cl);
        }
        Check(computeList_->Close(), "compute list Close");
        Check(compute_->Wait(fenceDirectToCompute_.Get(), v), "Wait (compute)");
        ID3D12CommandList* computeLists[] = {computeList_.Get()};
        compute_->ExecuteCommandLists(1, computeLists);
        // Compute -> direct: the indirect arguments are ready.
        Check(compute_->Signal(fenceComputeToDirect_.Get(), v), "Signal (compute)");
        Check(direct_->Wait(fenceComputeToDirect_.Get(), v), "Wait (direct)");

        Check(allocator_->Reset(), "allocator Reset");
        Check(list_->Reset(allocator_.Get(), nullptr), "list Reset");
        RecordMain(list_.Get());
        Check(list_->Close(), "list Close");
        ID3D12CommandList* lists[] = {list_.Get()};
        direct_->ExecuteCommandLists(1, lists);
        Check(swapChain_->Present(1, 0), "Present");
        WaitForGpu();
        DrainDebugMessages();
    }

private:
    void RecordMain(ID3D12GraphicsCommandList7* cl)
    {
        GpuBegin(cl, "Frame", 0);
        ID3D12DescriptorHeap* heaps[] = {srvHeap_.Get(), samplerHeap_.Get()};
        cl->SetDescriptorHeaps(2, heaps);

        {
            GpuBegin(cl, "Clear", 1);
            cl->ClearRenderTargetView(Rtv(0), kBlack, 0, nullptr);
            cl->ClearRenderTargetView(Rtv(1), kEnhancedClear, 0, nullptr);
            GpuEnd(cl);
        }

        {
            GpuBegin(cl, "EnhancedBarriers", 2);
            D3D12_GLOBAL_BARRIER global{};
            global.SyncBefore = D3D12_BARRIER_SYNC_NONE;
            global.SyncAfter = D3D12_BARRIER_SYNC_EXECUTE_INDIRECT;
            global.AccessBefore = D3D12_BARRIER_ACCESS_NO_ACCESS;
            global.AccessAfter = D3D12_BARRIER_ACCESS_INDIRECT_ARGUMENT;
            D3D12_BUFFER_BARRIER buffers[2]{};
            ID3D12Resource* bufferResources[2] = {indirectArgs_.Get(), indirectCount_.Get()};
            for (int i = 0; i < 2; ++i)
            {
                buffers[i].SyncBefore = D3D12_BARRIER_SYNC_NONE;
                buffers[i].SyncAfter = D3D12_BARRIER_SYNC_EXECUTE_INDIRECT;
                buffers[i].AccessBefore = D3D12_BARRIER_ACCESS_NO_ACCESS;
                buffers[i].AccessAfter = D3D12_BARRIER_ACCESS_INDIRECT_ARGUMENT;
                buffers[i].pResource = bufferResources[i];
                buffers[i].Offset = 0;
                buffers[i].Size = UINT64_MAX;
            }
            D3D12_TEXTURE_BARRIER texture = TextureBarrier(D3D12_BARRIER_SYNC_RENDER_TARGET, D3D12_BARRIER_SYNC_PIXEL_SHADING,
                                                           D3D12_BARRIER_ACCESS_RENDER_TARGET, D3D12_BARRIER_ACCESS_SHADER_RESOURCE,
                                                           D3D12_BARRIER_LAYOUT_RENDER_TARGET, D3D12_BARRIER_LAYOUT_SHADER_RESOURCE);
            D3D12_BARRIER_GROUP groups[3]{};
            groups[0].Type = D3D12_BARRIER_TYPE_GLOBAL;
            groups[0].NumBarriers = 1;
            groups[0].pGlobalBarriers = &global;
            groups[1].Type = D3D12_BARRIER_TYPE_BUFFER;
            groups[1].NumBarriers = 2;
            groups[1].pBufferBarriers = buffers;
            groups[2].Type = D3D12_BARRIER_TYPE_TEXTURE;
            groups[2].NumBarriers = 1;
            groups[2].pTextureBarriers = &texture;
            cl->Barrier(3, groups);
            GpuEnd(cl);
        }

        D3D12_CPU_DESCRIPTOR_HANDLE rt = Rtv(0);
        cl->OMSetRenderTargets(1, &rt, FALSE, nullptr);
        D3D12_VIEWPORT vp{0.0f, 0.0f, static_cast<float>(kWidth), static_cast<float>(kHeight), 0.0f, 1.0f};
        D3D12_RECT scissor{0, 0, static_cast<LONG>(kWidth), static_cast<LONG>(kHeight)};
        cl->RSSetViewports(1, &vp);
        cl->RSSetScissorRects(1, &scissor);
        cl->SetGraphicsRootSignature(graphicsRootSig_.Get());

        {
            GpuBegin(cl, "BindlessPass", 3);
            cl->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            // A: heap index from a constant (ModernEnhancedTex), sampler heap index 1.
            RectConstants a{{8, 8, 56, 56}, kHeapEnhancedTex, kSamplerPointClamp, {0, 0}};
            cl->SetPipelineState(bindlessPso_.Get());
            cl->SetGraphicsRoot32BitConstants(0, 8, &a, 0);
            cl->DrawInstanced(6, 1, 0, 0);
            // B: NonUniformResourceIndex(5 + SV_PrimitiveID): red / green per triangle.
            RectConstants b{{72, 8, 120, 56}, kHeapRedTex, kSamplerLinearWrap, {0, 0}};
            cl->SetPipelineState(bindlessNonUniformPso_.Get());
            cl->SetGraphicsRoot32BitConstants(0, 8, &b, 0);
            cl->DrawInstanced(6, 1, 0, 0);
            // C: heap index of a null SRV: samples (0, 0, 0, 0).
            RectConstants c{{8, 72, 56, 120}, kHeapNullSrv, kSamplerLinearWrap, {0, 0}};
            cl->SetPipelineState(bindlessPso_.Get());
            cl->SetGraphicsRoot32BitConstants(0, 8, &c, 0);
            cl->DrawInstanced(6, 1, 0, 0);
            // D: descriptor table t0..t7 (root parameter 1) indexed with a constant: tableTextures[6] = ModernGreenTex.
            RectConstants d{{72, 72, 120, 120}, kHeapGreenTex, kSamplerPointClamp, {0, 0}};
            cl->SetPipelineState(dynamicTablePso_.Get());
            cl->SetGraphicsRootDescriptorTable(1, srvHeap_->GetGPUDescriptorHandleForHeapStart());
            cl->SetGraphicsRoot32BitConstants(0, 8, &d, 0);
            cl->DrawInstanced(6, 1, 0, 0);
            GpuEnd(cl);
        }

        {
            GpuBegin(cl, "IndirectPass", 4);
            cl->SetPipelineState(indirectPso_.Get());
            cl->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            cl->ExecuteIndirect(commandSignature_.Get(), kIndirectMaxCommands, indirectArgs_.Get(), 0, indirectCount_.Get(), 0);
            GpuEnd(cl);
        }

        {
            GpuBegin(cl, "MeshPass", 6);
            cl->SetPipelineState(meshPso_.Get());
            cl->DispatchMesh(1, 1, 1);
            GpuEnd(cl);
        }

        {
            GpuBegin(cl, "GeometryShaderPass", 7);
            cl->SetPipelineState(gsPso_.Get());
            cl->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_POINTLIST);
            cl->DrawInstanced(1, 1, 0, 0);
            GpuEnd(cl);
        }

        {
            GpuBegin(cl, "TessellationPass", 8);
            cl->SetPipelineState(tessPso_.Get());
            cl->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_3_CONTROL_POINT_PATCHLIST);
            cl->DrawInstanced(3, 1, 0, 0);
            GpuEnd(cl);
        }

        {
            GpuBegin(cl, "EnhancedRestore", 9);
            D3D12_TEXTURE_BARRIER texture = TextureBarrier(D3D12_BARRIER_SYNC_PIXEL_SHADING, D3D12_BARRIER_SYNC_RENDER_TARGET,
                                                           D3D12_BARRIER_ACCESS_SHADER_RESOURCE, D3D12_BARRIER_ACCESS_RENDER_TARGET,
                                                           D3D12_BARRIER_LAYOUT_SHADER_RESOURCE, D3D12_BARRIER_LAYOUT_RENDER_TARGET);
            D3D12_BARRIER_GROUP group{};
            group.Type = D3D12_BARRIER_TYPE_TEXTURE;
            group.NumBarriers = 1;
            group.pTextureBarriers = &texture;
            cl->Barrier(1, &group);
            GpuEnd(cl);
        }

        {
            GpuBegin(cl, "PresentCopy", 10);
            UINT bb = swapChain_->GetCurrentBackBufferIndex();
            D3D12_RESOURCE_BARRIER pre[] = {
                Transition(rt_.Get(), D3D12_RESOURCE_STATE_RENDER_TARGET, D3D12_RESOURCE_STATE_COPY_SOURCE),
                Transition(backBuffers_[bb].Get(), D3D12_RESOURCE_STATE_PRESENT, D3D12_RESOURCE_STATE_COPY_DEST),
            };
            cl->ResourceBarrier(2, pre);
            cl->CopyResource(backBuffers_[bb].Get(), rt_.Get());
            D3D12_RESOURCE_BARRIER post[] = {
                Transition(rt_.Get(), D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_RENDER_TARGET),
                Transition(backBuffers_[bb].Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_PRESENT),
            };
            cl->ResourceBarrier(2, post);
            GpuEnd(cl);
        }

        GpuEnd(cl); // Frame
    }

    D3D12_TEXTURE_BARRIER TextureBarrier(D3D12_BARRIER_SYNC syncBefore, D3D12_BARRIER_SYNC syncAfter,
                                         D3D12_BARRIER_ACCESS accessBefore, D3D12_BARRIER_ACCESS accessAfter,
                                         D3D12_BARRIER_LAYOUT layoutBefore, D3D12_BARRIER_LAYOUT layoutAfter)
    {
        D3D12_TEXTURE_BARRIER t{};
        t.SyncBefore = syncBefore;
        t.SyncAfter = syncAfter;
        t.AccessBefore = accessBefore;
        t.AccessAfter = accessAfter;
        t.LayoutBefore = layoutBefore;
        t.LayoutAfter = layoutAfter;
        t.pResource = enhancedTex_.Get();
        t.Subresources.IndexOrFirstMipLevel = 0xFFFFFFFF; // all subresources
        t.Flags = D3D12_TEXTURE_BARRIER_FLAG_NONE;
        return t;
    }

    D3D12_CPU_DESCRIPTOR_HANDLE Rtv(UINT i) const
    {
        D3D12_CPU_DESCRIPTOR_HANDLE h = rtvHeap_->GetCPUDescriptorHandleForHeapStart();
        h.ptr += static_cast<SIZE_T>(i) * rtvStride_;
        return h;
    }

    void Init(HWND hwnd)
    {
        ComPtr<IDXGIFactory6> factory;
        ComPtr<ID3D12Device> base = CreateBaseDevice(factory, debugLayer_);
        Caps caps = QueryCaps(base.Get());
        if (caps.shaderModel < D3D_SHADER_MODEL_6_6) throw std::runtime_error("device reports no shader model 6.6");
        if (caps.bindingTier < D3D12_RESOURCE_BINDING_TIER_3) throw std::runtime_error("device reports resource binding tier < 3 (SM 6.6 heap indexing)");
        if (caps.meshTier < D3D12_MESH_SHADER_TIER_1) throw std::runtime_error("device reports no mesh shader support");
        if (!caps.enhancedBarriers || !caps.device10) throw std::runtime_error("runtime/device reports no enhanced barriers (ID3D12Device10)");
        Check(base.As(&device_), "ID3D12Device10");
        Name(device_.Get(), L"ModernDevice");
        if (debugLayer_)
        {
            Check(device_.As(&infoQueue_), "ID3D12InfoQueue");
            std::fprintf(stderr, "d3d12-modern-fixture: debug layer on\n");
        }

        D3D12_COMMAND_QUEUE_DESC qd{};
        qd.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
        Check(device_->CreateCommandQueue(&qd, IID_PPV_ARGS(&direct_)), "CreateCommandQueue (direct)");
        Name(direct_.Get(), L"ModernDirectQueue");
        qd.Type = D3D12_COMMAND_LIST_TYPE_COMPUTE;
        Check(device_->CreateCommandQueue(&qd, IID_PPV_ARGS(&compute_)), "CreateCommandQueue (compute)");
        Name(compute_.Get(), L"ModernComputeQueue");

        DXGI_SWAP_CHAIN_DESC1 sd{};
        sd.Width = kWidth;
        sd.Height = kHeight;
        sd.Format = kColorFormat;
        sd.SampleDesc.Count = 1;
        sd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        sd.BufferCount = kBackBufferCount;
        sd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        ComPtr<IDXGISwapChain1> sc1;
        Check(factory->CreateSwapChainForHwnd(direct_.Get(), hwnd, &sd, nullptr, nullptr, &sc1), "CreateSwapChainForHwnd");
        Check(sc1.As(&swapChain_), "IDXGISwapChain3");
        factory->MakeWindowAssociation(hwnd, DXGI_MWA_NO_ALT_ENTER);
        for (UINT i = 0; i < kBackBufferCount; ++i)
        {
            Check(swapChain_->GetBuffer(i, IID_PPV_ARGS(&backBuffers_[i])), "GetBuffer");
            std::wstring n = L"ModernBackBuffer" + std::to_wstring(i);
            Name(backBuffers_[i].Get(), n.c_str());
        }

        Check(device_->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&allocator_)), "CreateCommandAllocator (direct)");
        Name(allocator_.Get(), L"ModernDirectAllocator");
        Check(device_->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, allocator_.Get(), nullptr, IID_PPV_ARGS(&list_)), "CreateCommandList (direct)");
        Name(list_.Get(), L"ModernMainList");
        Check(device_->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_COMPUTE, IID_PPV_ARGS(&computeAllocator_)), "CreateCommandAllocator (compute)");
        Name(computeAllocator_.Get(), L"ModernComputeAllocator");
        Check(device_->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_COMPUTE, computeAllocator_.Get(), nullptr, IID_PPV_ARGS(&computeList_)), "CreateCommandList (compute)");
        Name(computeList_.Get(), L"ModernComputeList");
        Check(computeList_->Close(), "initial compute Close");

        Check(device_->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&fence_)), "CreateFence");
        Name(fence_.Get(), L"ModernFrameFence");
        Check(device_->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&fenceDirectToCompute_)), "CreateFence");
        Name(fenceDirectToCompute_.Get(), L"ModernFenceDirectToCompute");
        Check(device_->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&fenceComputeToDirect_)), "CreateFence");
        Name(fenceComputeToDirect_.Get(), L"ModernFenceComputeToDirect");
        fenceEvent_ = CreateEventW(nullptr, FALSE, FALSE, nullptr);

        CreateDescriptorHeaps();
        CreateResources(); // records the texture upload into list_ (still open) and executes it
        CreateRootSignatures();
        CreatePipelines();
        CreateCommandSignature();
    }

    void CreateDescriptorHeaps()
    {
        D3D12_DESCRIPTOR_HEAP_DESC hd{};
        hd.Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
        hd.NumDescriptors = kHeapSize;
        hd.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
        Check(device_->CreateDescriptorHeap(&hd, IID_PPV_ARGS(&srvHeap_)), "CBV/SRV/UAV heap");
        Name(srvHeap_.Get(), L"ModernResourceHeap");
        srvStride_ = device_->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);

        hd.Type = D3D12_DESCRIPTOR_HEAP_TYPE_SAMPLER;
        hd.NumDescriptors = 2;
        Check(device_->CreateDescriptorHeap(&hd, IID_PPV_ARGS(&samplerHeap_)), "sampler heap");
        Name(samplerHeap_.Get(), L"ModernSamplerHeap");
        UINT samplerStride = device_->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_SAMPLER);
        D3D12_SAMPLER_DESC s{};
        s.MaxLOD = D3D12_FLOAT32_MAX;
        s.ComparisonFunc = D3D12_COMPARISON_FUNC_NEVER;
        D3D12_CPU_DESCRIPTOR_HANDLE h = samplerHeap_->GetCPUDescriptorHandleForHeapStart();
        s.Filter = D3D12_FILTER_MIN_MAG_MIP_LINEAR;
        s.AddressU = s.AddressV = s.AddressW = D3D12_TEXTURE_ADDRESS_MODE_WRAP;
        device_->CreateSampler(&s, {h.ptr + kSamplerLinearWrap * samplerStride});
        s.Filter = D3D12_FILTER_MIN_MAG_MIP_POINT;
        s.AddressU = s.AddressV = s.AddressW = D3D12_TEXTURE_ADDRESS_MODE_CLAMP;
        device_->CreateSampler(&s, {h.ptr + kSamplerPointClamp * samplerStride});

        hd.Type = D3D12_DESCRIPTOR_HEAP_TYPE_RTV;
        hd.NumDescriptors = 2; // [0] ModernRT, [1] ModernEnhancedTex
        hd.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_NONE;
        Check(device_->CreateDescriptorHeap(&hd, IID_PPV_ARGS(&rtvHeap_)), "RTV heap");
        Name(rtvHeap_.Get(), L"ModernRtvHeap");
        rtvStride_ = device_->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_RTV);
    }

    D3D12_CPU_DESCRIPTOR_HANDLE Srv(UINT i) const
    {
        D3D12_CPU_DESCRIPTOR_HANDLE h = srvHeap_->GetCPUDescriptorHandleForHeapStart();
        h.ptr += static_cast<SIZE_T>(i) * srvStride_;
        return h;
    }

    void CreateResources()
    {
        auto defaultHeap = HeapProps(D3D12_HEAP_TYPE_DEFAULT);

        // ModernRT: legacy resource states (RENDER_TARGET), legacy barriers only.
        D3D12_RESOURCE_DESC rtDesc = TextureDesc(kWidth, kHeight, D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET);
        D3D12_CLEAR_VALUE black{kColorFormat, {kBlack[0], kBlack[1], kBlack[2], kBlack[3]}};
        Check(device_->CreateCommittedResource(&defaultHeap, D3D12_HEAP_FLAG_NONE, &rtDesc, D3D12_RESOURCE_STATE_RENDER_TARGET, &black, IID_PPV_ARGS(&rt_)), "ModernRT");
        Name(rt_.Get(), L"ModernRT");
        device_->CreateRenderTargetView(rt_.Get(), nullptr, Rtv(0));

        // ModernEnhancedTex: created with a barrier layout, enhanced barriers only.
        D3D12_RESOURCE_DESC1 enhancedDesc{};
        enhancedDesc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        enhancedDesc.Width = kEnhancedTexSize;
        enhancedDesc.Height = kEnhancedTexSize;
        enhancedDesc.DepthOrArraySize = 1;
        enhancedDesc.MipLevels = 1;
        enhancedDesc.Format = kColorFormat;
        enhancedDesc.SampleDesc.Count = 1;
        enhancedDesc.Flags = D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET;
        D3D12_CLEAR_VALUE enhancedClear{kColorFormat, {kEnhancedClear[0], kEnhancedClear[1], kEnhancedClear[2], kEnhancedClear[3]}};
        Check(device_->CreateCommittedResource3(&defaultHeap, D3D12_HEAP_FLAG_NONE, &enhancedDesc, D3D12_BARRIER_LAYOUT_RENDER_TARGET,
                                                &enhancedClear, nullptr, 0, nullptr, IID_PPV_ARGS(&enhancedTex_)), "ModernEnhancedTex");
        Name(enhancedTex_.Get(), L"ModernEnhancedTex");
        device_->CreateRenderTargetView(enhancedTex_.Get(), nullptr, Rtv(1));

        // Indirect argument and count buffers: written on the compute queue, enhanced barriers only.
        D3D12_RESOURCE_DESC1 argsDesc = BufferDesc1(64, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
        Check(device_->CreateCommittedResource3(&defaultHeap, D3D12_HEAP_FLAG_NONE, &argsDesc, D3D12_BARRIER_LAYOUT_UNDEFINED,
                                                nullptr, nullptr, 0, nullptr, IID_PPV_ARGS(&indirectArgs_)), "ModernIndirectArgs");
        Name(indirectArgs_.Get(), L"ModernIndirectArgs");
        D3D12_RESOURCE_DESC1 countDesc = BufferDesc1(16, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
        Check(device_->CreateCommittedResource3(&defaultHeap, D3D12_HEAP_FLAG_NONE, &countDesc, D3D12_BARRIER_LAYOUT_UNDEFINED,
                                                nullptr, nullptr, 0, nullptr, IID_PPV_ARGS(&indirectCount_)), "ModernIndirectCount");
        Name(indirectCount_.Get(), L"ModernIndirectCount");

        // ModernRedTex / ModernGreenTex: 1x1 textures (legacy), uploaded once before the first frame.
        D3D12_RESOURCE_DESC texDesc = TextureDesc(1, 1, D3D12_RESOURCE_FLAG_NONE);
        Check(device_->CreateCommittedResource(&defaultHeap, D3D12_HEAP_FLAG_NONE, &texDesc, D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&redTex_)), "ModernRedTex");
        Name(redTex_.Get(), L"ModernRedTex");
        Check(device_->CreateCommittedResource(&defaultHeap, D3D12_HEAP_FLAG_NONE, &texDesc, D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&greenTex_)), "ModernGreenTex");
        Name(greenTex_.Get(), L"ModernGreenTex");
        auto uploadHeap = HeapProps(D3D12_HEAP_TYPE_UPLOAD);
        D3D12_RESOURCE_DESC uploadDesc{};
        uploadDesc.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
        uploadDesc.Width = 2 * D3D12_TEXTURE_DATA_PLACEMENT_ALIGNMENT;
        uploadDesc.Height = 1;
        uploadDesc.DepthOrArraySize = 1;
        uploadDesc.MipLevels = 1;
        uploadDesc.SampleDesc.Count = 1;
        uploadDesc.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
        Check(device_->CreateCommittedResource(&uploadHeap, D3D12_HEAP_FLAG_NONE, &uploadDesc, D3D12_RESOURCE_STATE_GENERIC_READ, nullptr, IID_PPV_ARGS(&upload_)), "ModernUpload");
        Name(upload_.Get(), L"ModernUpload");
        uint8_t* mapped = nullptr;
        D3D12_RANGE none{0, 0};
        Check(upload_->Map(0, &none, reinterpret_cast<void**>(&mapped)), "Map");
        const uint8_t red[4] = {255, 0, 0, 255}, green[4] = {0, 255, 0, 255};
        std::memcpy(mapped, red, 4);
        std::memcpy(mapped + D3D12_TEXTURE_DATA_PLACEMENT_ALIGNMENT, green, 4);
        upload_->Unmap(0, nullptr);

        ID3D12Resource* textures[2] = {redTex_.Get(), greenTex_.Get()};
        for (UINT i = 0; i < 2; ++i)
        {
            D3D12_TEXTURE_COPY_LOCATION dst{};
            dst.pResource = textures[i];
            dst.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
            dst.SubresourceIndex = 0;
            D3D12_TEXTURE_COPY_LOCATION src{};
            src.pResource = upload_.Get();
            src.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
            src.PlacedFootprint.Offset = i * D3D12_TEXTURE_DATA_PLACEMENT_ALIGNMENT;
            src.PlacedFootprint.Footprint = {kColorFormat, 1, 1, 1, D3D12_TEXTURE_DATA_PITCH_ALIGNMENT};
            list_->CopyTextureRegion(&dst, 0, 0, 0, &src, nullptr);
        }
        D3D12_RESOURCE_BARRIER toSrv[2] = {
            Transition(redTex_.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE),
            Transition(greenTex_.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE),
        };
        list_->ResourceBarrier(2, toSrv);
        Check(list_->Close(), "upload Close");
        ID3D12CommandList* lists[] = {list_.Get()};
        direct_->ExecuteCommandLists(1, lists);
        WaitForGpu();

        // SRVs: every slot is written (null SRVs where nothing is bound).
        D3D12_SHADER_RESOURCE_VIEW_DESC srv{};
        srv.Format = kColorFormat;
        srv.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
        srv.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
        srv.Texture2D.MipLevels = 1;
        for (UINT i = 0; i < kHeapSize; ++i) device_->CreateShaderResourceView(nullptr, &srv, Srv(i));
        device_->CreateShaderResourceView(enhancedTex_.Get(), &srv, Srv(kHeapEnhancedTex));
        device_->CreateShaderResourceView(redTex_.Get(), &srv, Srv(kHeapRedTex));
        device_->CreateShaderResourceView(greenTex_.Get(), &srv, Srv(kHeapGreenTex));
    }

    ComPtr<ID3D12RootSignature> CreateRootSignature(const D3D12_ROOT_SIGNATURE_DESC1& desc, const wchar_t* name)
    {
        D3D12_VERSIONED_ROOT_SIGNATURE_DESC v{};
        v.Version = D3D_ROOT_SIGNATURE_VERSION_1_1;
        v.Desc_1_1 = desc;
        ComPtr<ID3DBlob> blob, err;
        HRESULT hr = D3D12SerializeVersionedRootSignature(&v, &blob, &err);
        if (FAILED(hr) && err) std::fprintf(stderr, "%s\n", static_cast<const char*>(err->GetBufferPointer()));
        Check(hr, "D3D12SerializeVersionedRootSignature");
        ComPtr<ID3D12RootSignature> rs;
        Check(device_->CreateRootSignature(0, blob->GetBufferPointer(), blob->GetBufferSize(), IID_PPV_ARGS(&rs)), "CreateRootSignature");
        Name(rs.Get(), name);
        return rs;
    }

    void CreateRootSignatures()
    {
        // Graphics: [0] 8 x 32-bit constants at b0, [1] table { SRV t0..t7 = heap slots 0..7 };
        // heaps directly indexed (SM 6.6).
        D3D12_DESCRIPTOR_RANGE1 range{D3D12_DESCRIPTOR_RANGE_TYPE_SRV, kHeapSize, 0, 0, D3D12_DESCRIPTOR_RANGE_FLAG_NONE, 0};
        D3D12_ROOT_PARAMETER1 gp[2]{};
        gp[0].ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS;
        gp[0].Constants = {0, 0, 8};
        gp[0].ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
        gp[1].ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE;
        gp[1].DescriptorTable = {1, &range};
        gp[1].ShaderVisibility = D3D12_SHADER_VISIBILITY_PIXEL;
        D3D12_ROOT_SIGNATURE_DESC1 g{};
        g.NumParameters = 2;
        g.pParameters = gp;
        g.Flags = D3D12_ROOT_SIGNATURE_FLAG_CBV_SRV_UAV_HEAP_DIRECTLY_INDEXED | D3D12_ROOT_SIGNATURE_FLAG_SAMPLER_HEAP_DIRECTLY_INDEXED;
        graphicsRootSig_ = CreateRootSignature(g, L"ModernGraphicsRootSignature");

        // Compute: [0] root UAV u0 (indirect args), [1] root UAV u1 (count).
        D3D12_ROOT_PARAMETER1 cp[2]{};
        for (UINT i = 0; i < 2; ++i)
        {
            cp[i].ParameterType = D3D12_ROOT_PARAMETER_TYPE_UAV;
            cp[i].Descriptor = {i, 0, D3D12_ROOT_DESCRIPTOR_FLAG_NONE};
            cp[i].ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
        }
        D3D12_ROOT_SIGNATURE_DESC1 c{};
        c.NumParameters = 2;
        c.pParameters = cp;
        computeRootSig_ = CreateRootSignature(c, L"ModernComputeRootSignature");
    }

    ComPtr<ID3D12PipelineState> Graphics(const wchar_t* name, D3D12_PRIMITIVE_TOPOLOGY_TYPE topology,
                                         const std::vector<char>& vs, const std::vector<char>& ps,
                                         const std::vector<char>* gs = nullptr, const std::vector<char>* hs = nullptr,
                                         const std::vector<char>* ds = nullptr)
    {
        D3D12_GRAPHICS_PIPELINE_STATE_DESC d{};
        d.pRootSignature = graphicsRootSig_.Get();
        d.VS = Bytecode(vs);
        d.PS = Bytecode(ps);
        if (gs) d.GS = Bytecode(*gs);
        if (hs) d.HS = Bytecode(*hs);
        if (ds) d.DS = Bytecode(*ds);
        d.BlendState = OpaqueBlend();
        d.SampleMask = UINT_MAX;
        d.RasterizerState = NoCullRasterizer();
        d.DepthStencilState.DepthEnable = FALSE;
        d.DepthStencilState.StencilEnable = FALSE;
        d.PrimitiveTopologyType = topology;
        d.NumRenderTargets = 1;
        d.RTVFormats[0] = kColorFormat;
        d.SampleDesc.Count = 1;
        ComPtr<ID3D12PipelineState> pso;
        Check(device_->CreateGraphicsPipelineState(&d, IID_PPV_ARGS(&pso)), "CreateGraphicsPipelineState");
        Name(pso.Get(), name);
        return pso;
    }

    void CreatePipelines()
    {
        auto vsRect = ReadShader(L"VSRect"), psBindless = ReadShader(L"PSBindless"), psNonUniform = ReadShader(L"PSBindlessNonUniform");
        auto psDynamicTable = ReadShader(L"PSDynamicTable");
        auto psColor = ReadShader(L"PSColor"), vsIndirect = ReadShader(L"VSIndirect"), cs = ReadShader(L"CSIndirectArgs");
        auto as = ReadShader(L"ASMain"), ms = ReadShader(L"MSMain");
        auto vsPoint = ReadShader(L"VSPoint"), gs = ReadShader(L"GSMain");
        auto vsPatch = ReadShader(L"VSPatch"), hs = ReadShader(L"HSMain"), ds = ReadShader(L"DSMain");

        bindlessPso_ = Graphics(L"ModernBindlessPso", D3D12_PRIMITIVE_TOPOLOGY_TYPE_TRIANGLE, vsRect, psBindless);
        bindlessNonUniformPso_ = Graphics(L"ModernBindlessNonUniformPso", D3D12_PRIMITIVE_TOPOLOGY_TYPE_TRIANGLE, vsRect, psNonUniform);
        dynamicTablePso_ = Graphics(L"ModernDynamicTablePso", D3D12_PRIMITIVE_TOPOLOGY_TYPE_TRIANGLE, vsRect, psDynamicTable);
        indirectPso_ = Graphics(L"ModernIndirectPso", D3D12_PRIMITIVE_TOPOLOGY_TYPE_TRIANGLE, vsIndirect, psColor);
        gsPso_ = Graphics(L"ModernGeometryShaderPso", D3D12_PRIMITIVE_TOPOLOGY_TYPE_POINT, vsPoint, psColor, &gs);
        tessPso_ = Graphics(L"ModernTessellationPso", D3D12_PRIMITIVE_TOPOLOGY_TYPE_PATCH, vsPatch, psColor, nullptr, &hs, &ds);

        MeshStream stream{};
        stream.rootSignature.value = graphicsRootSig_.Get();
        stream.as.value = Bytecode(as);
        stream.ms.value = Bytecode(ms);
        stream.ps.value = Bytecode(psColor);
        stream.blend.value = OpaqueBlend();
        stream.sampleMask.value = UINT_MAX;
        stream.rasterizer.value = NoCullRasterizer();
        stream.depthStencil.value.DepthEnable = FALSE;
        stream.depthStencil.value.StencilEnable = FALSE;
        stream.rtFormats.value.NumRenderTargets = 1;
        stream.rtFormats.value.RTFormats[0] = kColorFormat;
        stream.sampleDesc.value.Count = 1;
        D3D12_PIPELINE_STATE_STREAM_DESC sd{sizeof(stream), &stream};
        Check(device_->CreatePipelineState(&sd, IID_PPV_ARGS(&meshPso_)), "CreatePipelineState (mesh)");
        Name(meshPso_.Get(), L"ModernMeshPso");

        D3D12_COMPUTE_PIPELINE_STATE_DESC cd{};
        cd.pRootSignature = computeRootSig_.Get();
        cd.CS = Bytecode(cs);
        Check(device_->CreateComputePipelineState(&cd, IID_PPV_ARGS(&computePso_)), "CreateComputePipelineState");
        Name(computePso_.Get(), L"ModernIndirectArgsPso");
    }

    void CreateCommandSignature()
    {
        D3D12_INDIRECT_ARGUMENT_DESC args[2]{};
        args[0].Type = D3D12_INDIRECT_ARGUMENT_TYPE_CONSTANT;
        args[0].Constant.RootParameterIndex = 0;
        args[0].Constant.DestOffsetIn32BitValues = 0;
        args[0].Constant.Num32BitValuesToSet = 1;
        args[1].Type = D3D12_INDIRECT_ARGUMENT_TYPE_DRAW;
        D3D12_COMMAND_SIGNATURE_DESC d{};
        d.ByteStride = kIndirectStride;
        d.NumArgumentDescs = 2;
        d.pArgumentDescs = args;
        Check(device_->CreateCommandSignature(&d, graphicsRootSig_.Get(), IID_PPV_ARGS(&commandSignature_)), "CreateCommandSignature");
        Name(commandSignature_.Get(), L"ModernCommandSignature");
    }

    void WaitForGpu()
    {
        if (!direct_ || !fence_) return;
        const UINT64 value = ++fenceValue_;
        Check(direct_->Signal(fence_.Get(), value), "Signal (frame)");
        if (fence_->GetCompletedValue() < value)
        {
            Check(fence_->SetEventOnCompletion(value, fenceEvent_), "SetEventOnCompletion");
            WaitForSingleObject(fenceEvent_, INFINITE);
        }
    }

    void DrainDebugMessages()
    {
        if (!infoQueue_) return;
        UINT64 n = infoQueue_->GetNumStoredMessages();
        for (UINT64 i = 0; i < n; ++i)
        {
            SIZE_T size = 0;
            infoQueue_->GetMessage(i, nullptr, &size);
            std::vector<char> buf(size);
            auto* m = reinterpret_cast<D3D12_MESSAGE*>(buf.data());
            if (SUCCEEDED(infoQueue_->GetMessage(i, m, &size)))
                std::fprintf(stderr, "d3d12 debug [%d/%d]: %s\n", static_cast<int>(m->Severity), static_cast<int>(m->ID), m->pDescription);
        }
        infoQueue_->ClearStoredMessages();
    }

    bool debugLayer_ = false;
    ComPtr<ID3D12Device10> device_;
    ComPtr<ID3D12InfoQueue> infoQueue_;
    ComPtr<ID3D12CommandQueue> direct_, compute_;
    ComPtr<IDXGISwapChain3> swapChain_;
    ComPtr<ID3D12Resource> backBuffers_[kBackBufferCount];
    ComPtr<ID3D12DescriptorHeap> srvHeap_, samplerHeap_, rtvHeap_;
    UINT srvStride_ = 0, rtvStride_ = 0;
    ComPtr<ID3D12Resource> rt_, enhancedTex_, indirectArgs_, indirectCount_, redTex_, greenTex_, upload_;
    ComPtr<ID3D12RootSignature> graphicsRootSig_, computeRootSig_;
    ComPtr<ID3D12PipelineState> bindlessPso_, bindlessNonUniformPso_, dynamicTablePso_, indirectPso_, meshPso_, gsPso_, tessPso_, computePso_;
    ComPtr<ID3D12CommandSignature> commandSignature_;
    ComPtr<ID3D12CommandAllocator> allocator_, computeAllocator_;
    ComPtr<ID3D12GraphicsCommandList7> list_, computeList_;
    ComPtr<ID3D12Fence> fence_, fenceDirectToCompute_, fenceComputeToDirect_;
    HANDLE fenceEvent_ = nullptr;
    UINT64 fenceValue_ = 0, syncValue_ = 0;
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
            auto device = CreateBaseDevice(factory, false);
            Caps c = QueryCaps(device.Get());
            std::printf("highestShaderModel=0x%x resourceBindingTier=%d meshShaderTier=%d enhancedBarriers=%d device10=%d\n",
                        static_cast<unsigned>(c.shaderModel), static_cast<int>(c.bindingTier), static_cast<int>(c.meshTier),
                        static_cast<int>(c.enhancedBarriers), c.device10 ? 1 : 0);
            return 0;
        }

        WNDCLASSEXW wc{sizeof(wc)};
        wc.lpfnWndProc = WndProc;
        wc.hInstance = GetModuleHandleW(nullptr);
        wc.hCursor = LoadCursorW(nullptr, MAKEINTRESOURCEW(32512)) /* IDC_ARROW */;
        wc.lpszClassName = L"PixCliD3D12ModernFixture";
        RegisterClassExW(&wc);
        RECT r{0, 0, static_cast<LONG>(kWidth), static_cast<LONG>(kHeight)};
        AdjustWindowRect(&r, WS_OVERLAPPEDWINDOW, FALSE);
        HWND hwnd = CreateWindowExW(0, wc.lpszClassName, L"pix-cli D3D12 modern fixture", WS_OVERLAPPEDWINDOW,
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
        std::fprintf(stderr, "d3d12-modern-fixture: rendered %lld frames\n", frame);
        return 0;
    }
    catch (const std::exception& e)
    {
        std::fprintf(stderr, "d3d12-modern-fixture: %s\n", e.what());
        return 1;
    }
}
