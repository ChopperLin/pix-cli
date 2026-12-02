# Checking serialized DXR structures on a replay adapter

Use this probe when PIX fails during resource recreation and a capture contains raytracing acceleration structures. It uses the identifiers from the official pixtool C++ export and calls the D3D12 driver on the selected adapter. It creates a device and performs a compatibility query. It submits no rendering or deserialization commands.

1. Save the JSON output from `pix-cli gpu.export-cpp --capture FILE --out NEW_DIRECTORY`. Allow space for a complete export.
2. Run `python from_export.py EXPORT-RECEIPT.json` on Windows. Read `data.identifiers[].bytes` and the count for each distinct identifier. The parser supports the single XPRESS acceleration-structure block observed in PIX 2610.28. It checks compression block boundaries and the final decoded byte count. Other export layouts can produce an error.
3. In an x64 Visual Studio developer prompt, build `main.cpp` with `cl /nologo /std:c++17 /EHsc main.cpp d3d12.lib dxgi.lib dxguid.lib /Fe:dxr-id.exe`. Use a Windows SDK that includes `ID3D12SDKConfiguration1`. Build in a scratch directory.
4. Run `dxr-id.exe ADAPTER_LUID AGILITY_VERSION AGILITY_DIRECTORY HEX_IDENTIFIER` for each distinct identifier. Use the decimal LUID of the actual playback adapter. For the tested PIX 2610.28 installation, the D3D12Core in its AgilitySDK directory is version 620. Record the exact adapter, driver, build, identifier and result.

A rejected identifier establishes that the queried adapter/driver does not accept that serialization header. To identify the first failing call inside PIX, separate playback evidence is required. A small DXR capture taken on the replay machine provides a positive control. [D3D12 compatibility query](https://learn.microsoft.com/en-us/windows/win32/api/d3d12/nf-d3d12-id3d12device5-checkdrivermatchingidentifier)
