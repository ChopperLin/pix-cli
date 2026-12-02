"""Extract the driver identifiers used by PIX 2610.28's exported DXR restore calls.
Supports the observed sequential resource-reader layout with a single AS block.
"""
import argparse
from collections import Counter
import ctypes as ct
import json
from pathlib import Path
import re
import struct

BUILD = "WinPIX_release_2610.28001"
SIGNATURE = bytes.fromhex("0a51e5c0")
FUNCTION = re.compile(r"^void (\w+)\([^\n]*\)\s*\{(.*?)^\}", re.M | re.S)
READ = r"g_resourceReader->Read\(\w+, (\d+)\);"
STEP = re.compile(r"^\s*(Create\w+_\d+)\(\);|" + READ, re.M)
AS_READ = re.compile(r"g_resourceReader->Read\(accelStructureData, (\d+)\);")
AS_CALL = re.compile(r"^\s*(RecreateAccelStructure_\w+)\(accelStructureData.data\(\), offset\);", re.M)


def require(condition, message):
    if not condition:
        raise ValueError(message)


def decompress(packed):
    length = struct.unpack_from("<Q", packed, 8)[0]
    require(0 < length <= 512 * 1024**2, "Unsupported decoded block size")
    api = ct.WinDLL("cabinet", use_last_error=True)
    handle = ct.c_void_p()
    if not api.CreateDecompressor(3, None, ct.byref(handle)):  # COMPRESS_ALGORITHM_XPRESS
        raise ct.WinError(ct.get_last_error())
    try:
        raw = ct.create_string_buffer(length)
        actual = ct.c_size_t()
        if not api.Decompress(handle, packed, ct.c_size_t(len(packed)), raw, ct.c_size_t(length), ct.byref(actual)):
            raise ct.WinError(ct.get_last_error())
        require(actual.value == length, "Decoded block length mismatch")
        return raw
    finally:
        api.CloseDecompressor(handle)


def inspect(receipt):
    data = receipt["data"]
    require(receipt["ok"] and receipt["operation"] == "gpu.export-cpp"
            and receipt["provenance"]["pix"]["buildTag"] == BUILD, "Expected successful 2610.28 gpu.export-cpp receipt")
    directory = Path(data["outputDirectory"])
    main = (directory / "FrameResources.cpp").read_text()
    order = re.findall(r"^\s*CreateAppResources_(\d+)\(\);", main, re.M)
    require(order and len(set(order)) == len(order), "Unsupported resource initialization order")
    init = "\n".join((directory / f"FrameResources_{n}.cpp").read_text() for n in order)
    blocks = list(AS_READ.finditer(init))
    require(len(blocks) == 1, "Expected exactly one exported acceleration structure data block")
    block = blocks[0]
    sizes = {}
    for glob in ("CreateAndInitResources_*.cpp", "CreatePSOs*.cpp", "CreateStateObjects*.cpp"):
        for path in directory.glob(glob):
            for fn, body in FUNCTION.findall(path.read_text()):
                require(fn not in sizes, f"Repeated creation function {fn}")
                sizes[fn] = [int(n) for n in re.findall(READ, body)]

    file_offset = 0
    with (directory / "resources.bin").open("rb") as stream:
        for step in STEP.finditer(init, 0, block.start()):
            for size in sizes[step[1]] if step[1] else [int(step[2])]:
                stream.seek(file_offset)
                require(stream.read(4) == SIGNATURE, f"Unexpected compression header at {file_offset}")
                file_offset += size
        stream.seek(file_offset)
        packed_length = int(block[1])
        require(0 < packed_length <= 512 * 1024**2, "Unsupported compressed block size")
        packed = stream.read(packed_length)
        require(len(packed) == packed_length and packed[:4] == SIGNATURE, "Acceleration structure block not found")
    raw = decompress(packed)
    descriptions = {}
    for path in directory.glob("AccelStructureRecreation*.cpp"):
        for fn, body in FUNCTION.findall(path.read_text()):
            guid = re.search(r"DriverOpaqueGUID = \{([^}]+)\};", body)
            version = "memcpy(driverMatchingIdentifier.DriverOpaqueVersioningData, &accelStructureData[offset], 16);"
            before, sep, after = body.partition(version)
            require(guid and sep and "offset +=" not in before and after.lstrip().startswith("offset += 16;"),
                    f"Unrecognized driver identifier in {fn}")
            require("D3D12_RAYTRACING_ACCELERATION_STRUCTURE_COPY_MODE_DESERIALIZE" in body,
                    f"No deserialize command in {fn}")
            increments = re.findall(r"offset \+= ([^;]+);", after)
            require(all(x.isdecimal() for x in increments), f"Unrecognized offset increment in {fn}")
            descriptions[fn] = (struct.pack("<IHH8B", *(int(x, 16) for x in guid[1].split(","))),
                                sum(map(int, increments)))
    cursor = 0
    counts = Counter()
    examples = {}
    for fn in AS_CALL.findall(init, block.end()):
        guid, size = descriptions[fn]
        require(size >= 16 and cursor + size <= len(raw), f"Invalid record size in {fn}")
        identifier = (guid + raw[cursor:cursor + 16]).hex()
        counts[identifier] += 1
        examples.setdefault(identifier, {"function": fn, "decodedOffset": cursor})
        cursor += size
    require(cursor == len(raw), "Exported function offsets do not cover the decoded block")
    return {"capture": data["input"], "pixBuild": BUILD, "compressedBlockOffset": file_offset,
            "compressedBytes": packed_length, "decodedBytes": cursor, "structures": sum(counts.values()),
            "identifiers": [{"bytes": key, "count": n, "example": examples[key]} for key, n in counts.items()]}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("receipt", type=Path)
    args = parser.parse_args()
    try:
        facts = inspect(json.loads(args.receipt.read_bytes()))
    except (OSError, ValueError, KeyError, TypeError, struct.error) as error:
        print(json.dumps({"schema": "pix-dxr-identifier/1", "ok": False, "error": str(error)}))
        raise SystemExit(1)
    print(json.dumps({"schema": "pix-dxr-identifier/1", "ok": True, "data": facts}, indent=2))
