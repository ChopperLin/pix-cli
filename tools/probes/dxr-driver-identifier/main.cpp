// Read-only D3D12 compatibility check. Input is the exact 32-byte identifier in an
// exported serialized acceleration structure header, in memory byte order.
#include <windows.h>
#include <d3d12.h>
#include <dxgi1_6.h>
#include <wrl/client.h>
#include <charconv>
#include <cstdio>
#include <cstring>
#include <string_view>

using Microsoft::WRL::ComPtr;

int main(int argc, char** argv)
{
    if (argc != 5) {
        std::fprintf(stderr, "usage: dxr-id <adapter-LUID-decimal> <agility-version> <agility-directory> <64-hex-digits>\n");
        return 2;
    }
    unsigned long long luid = 0;
    unsigned sdk = 0;
    auto parse = [](const char* s, auto& dest) {
        auto end = s + std::strlen(s);
        auto result = std::from_chars(s, end, dest);
        return result.ec == std::errc() && result.ptr == end;
    };
    if (!parse(argv[1], luid) || !parse(argv[2], sdk)) return 2;
    D3D12_SERIALIZED_DATA_DRIVER_MATCHING_IDENTIFIER identifier{};
    static_assert(sizeof(identifier) == 32);
    std::string_view hex(argv[4]);
    if (hex.size() != 2 * sizeof(identifier)) return 2;
    auto bytes = reinterpret_cast<unsigned char*>(&identifier);
    for (size_t i = 0; i < sizeof(identifier); i++) {
        auto start = hex.data() + 2 * i;
        auto result = std::from_chars(start, start + 2, bytes[i], 16);
        if (result.ec != std::errc() || result.ptr != start + 2) return 2;
    }

    auto failed = [](HRESULT hr, const char* op) {
        if (SUCCEEDED(hr)) return false;
        std::fprintf(stderr, "%s HRESULT=0x%08lX\n", op, static_cast<unsigned long>(hr));
        return true;
    };
    ComPtr<IDXGIFactory4> dxgi;
    if (failed(CreateDXGIFactory1(IID_PPV_ARGS(&dxgi)), "CreateDXGIFactory1")) return 1;
    ComPtr<IDXGIAdapter1> adapter;
    LUID adapterLuid{static_cast<DWORD>(luid), static_cast<LONG>(luid >> 32)};
    if (failed(dxgi->EnumAdapterByLuid(adapterLuid, IID_PPV_ARGS(&adapter)), "EnumAdapterByLuid")) return 1;
    DXGI_ADAPTER_DESC1 desc{};
    if (failed(adapter->GetDesc1(&desc), "GetDesc1")) return 1;
    ComPtr<ID3D12SDKConfiguration1> config;
    if (failed(D3D12GetInterface(CLSID_D3D12SDKConfiguration, IID_PPV_ARGS(&config)), "D3D12GetInterface")) return 1;
    ComPtr<ID3D12DeviceFactory> factory;
    if (failed(config->CreateDeviceFactory(sdk, argv[3], IID_PPV_ARGS(&factory)), "CreateDeviceFactory")) return 1;
    ComPtr<ID3D12Device5> device;
    if (failed(factory->CreateDevice(adapter.Get(), D3D_FEATURE_LEVEL_12_0, IID_PPV_ARGS(&device)), "CreateDevice")) return 1;
    auto status = device->CheckDriverMatchingIdentifier(D3D12_SERIALIZED_DATA_RAYTRACING_ACCELERATION_STRUCTURE, &identifier);
    const char* name = "unknown";
    switch (status) {
        case D3D12_DRIVER_MATCHING_IDENTIFIER_COMPATIBLE_WITH_DEVICE: name = "COMPATIBLE_WITH_DEVICE"; break;
        case D3D12_DRIVER_MATCHING_IDENTIFIER_UNSUPPORTED_TYPE: name = "UNSUPPORTED_TYPE"; break;
        case D3D12_DRIVER_MATCHING_IDENTIFIER_UNRECOGNIZED: name = "UNRECOGNIZED"; break;
        case D3D12_DRIVER_MATCHING_IDENTIFIER_INCOMPATIBLE_VERSION: name = "INCOMPATIBLE_VERSION"; break;
        case D3D12_DRIVER_MATCHING_IDENTIFIER_INCOMPATIBLE_TYPE: name = "INCOMPATIBLE_TYPE"; break;
    }
    std::printf("{\"adapterLuid\":%llu,\"vendorId\":%u,\"deviceId\":%u,\"dedicatedBytes\":%llu,"
        "\"agilityVersion\":%u,\"identifier\":\"%s\",\"status\":%u,\"statusName\":\"%s\"}\n",
        luid, desc.VendorId, desc.DeviceId, static_cast<unsigned long long>(desc.DedicatedVideoMemory), sdk, argv[4], static_cast<unsigned>(status), name);
    return 0;
}
