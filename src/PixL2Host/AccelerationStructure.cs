using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace PixL2Host;

/// <summary>
/// G6.1: PIX's acceleration structure viewer for one acceleration structure at one work item,
/// through PIX's own public WinPixAccelerationStructureRequest (PIX_OP_VIEW_ACCELERATION_STRUCTURE;
/// request u32 Global ID, u64 engine resource id, u32 before). Response, parsed exactly as the
/// GUI's hierarchy tree reads it and required to be consumed completely: u32 type;
/// u32 n + PixRaytracingInstanceDesc[n]; u32 n CLAS (desc, u32 size + bytes, i64 size in video
/// memory); u32 n clustered BLAS (u32 k + i64[k], i64); u32 n BLAS (u32 g + PixRaytracingGeometryDesc[g],
/// u32 size + geometry data bytes, u32 t + PixRaytracingTransform3x4[t], u32 a + PixRaytracingAABB[a],
/// i64 size in video memory); u32 n OMM arrays (u32 m + desc[m], u32 size + bytes, u64);
/// u32 n partitions (float[3], u32 instance count).
/// The acceleration structure is named by its API object id (mapped to PIX's engine id through
/// PIX_OP_PREFETCH_ALL_RESOURCES) or, when omitted, is the single acceleration structure PIX lists as
/// bound at the work item (PIX_OP_GET_ACTIVE_RESOURCES_LIST).
/// Geometry data blobs go to request.artifactDirectory; triangle vertices and indices are decoded
/// for 32-bit float positions and 16/32-bit indices, bounded by request.maxVertices.
/// </summary>
internal static class AccelerationStructure
{
    private const int DxgiR32G32B32Float = 6, DxgiR32G32Float = 16, DxgiR32G32B32A32Float = 2, DxgiR16Uint = 57, DxgiR32Uint = 42;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Run(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        uint gid = request["globalId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.globalId is required.");
        ulong? apiObjectId = request["apiObjectId"]?.GetValue<ulong>();
        bool before = request["before"]?.GetValue<bool>() ?? false;
        int maxInstances = request["maxInstances"]?.GetValue<int>() ?? 256;
        int maxGeometries = request["maxGeometries"]?.GetValue<int>() ?? 64;
        int maxVertices = request["maxVertices"]?.GetValue<int>() ?? 64;
        string? artifactDir = request["artifactDirectory"]?.GetValue<string>();

        using var session = Session.Open(capture, timeout, ignore, lockMs);

        var across = ActiveResources.AcrossStages(session, gid, 16, out var active);
        var asPairs = across.Where(x => x.BindPoint.Desc.Type == PixGpuResourceType.PIX_GPU_RESOURCE_ACCELERATION_STRUCTURE).ToList();
        var asBindPoints = asPairs.Select(x => x.BindPoint).ToList();
        var bound = new JsonArray(asPairs.Select(x =>
        {
            var j = ActiveResources.BindPointJson(x.BindPoint);
            j.Insert(0, "queriedStage", x.Query);
            return (JsonNode)j;
        }).ToArray());

        ulong engineId;
        string selection;
        var equivalent = new JsonArray();
        if (apiObjectId is ulong api)
        {
            var table = session.EngineResources();
            var matches = table.Where(r => r.ApiRef == api).ToList();
            if (matches.Count == 0) throw new HostException("resource.not_found", $"PIX's engine resource table has no resource with API object id {api}.");
            foreach (var m in matches) equivalent.Add(new JsonObject { ["engineResourceId"] = m.Id, ["type"] = ActiveResources.Name(m.Type, "PIX_GPU_RESOURCE_") });
            // Prefer the engine id PIX itself binds at this work item, then one PIX types as an acceleration structure.
            var boundMatch = asBindPoints.Where(b => b.Desc.ApiRef == api).Select(b => (ulong?)b.Desc.Id).FirstOrDefault();
            var typed = matches.Where(m => m.Type == PixGpuResourceType.PIX_GPU_RESOURCE_ACCELERATION_STRUCTURE).Select(m => (ulong?)m.Id).FirstOrDefault();
            engineId = boundMatch ?? typed ?? matches[0].Id;
            selection = boundMatch != null ? "api object id, engine id bound at the work item" : typed != null ? "api object id, engine id typed as acceleration structure" : "api object id, first engine id";
        }
        else
        {
            var distinct = asBindPoints.GroupBy(b => b.Desc.Id).Select(g => g.First()).ToList();
            if (distinct.Count != 1)
                throw new HostException(distinct.Count == 0 ? "resource.not_found" : "resource.ambiguous",
                    $"PIX lists {distinct.Count} acceleration structures bound at Global ID {gid}; pass the API object id.",
                    new JsonObject
                    {
                        ["boundAccelerationStructures"] = bound.DeepClone(),
                        ["bindPointTotal"] = across.Count,
                    });
            engineId = distinct[0].Desc.Id;
            apiObjectId = distinct[0].Desc.ApiRef;
            selection = "the one acceleration structure bound at the work item";
        }

        var req = session.Run(new WinPixAccelerationStructureRequest(session.Document, gid, engineId, before), "WinPixAccelerationStructureRequest");
        byte[] blob = req.ResponseBlob ?? Array.Empty<byte>();
        var result = Parse(blob, maxInstances, maxGeometries, maxVertices, artifactDir);
        result["globalId"] = gid;
        result["before"] = before;
        result["resource"] = new JsonObject { ["apiObjectId"] = apiObjectId, ["engineResourceId"] = engineId, ["selection"] = selection, ["engineIds"] = equivalent };
        result["boundAccelerationStructures"] = bound;
        result["responseBytes"] = blob.Length;
        result["session"] = session.Steps.DeepClone();
        return result;
    }

    private sealed class Reader(byte[] blob)
    {
        private readonly BlobParser p = new(blob);
        public int Remaining => p.BytesRemaining;

        public T Struct<T>(string what) where T : struct =>
            p.ParseStruct<T>(out T t) ? t : throw new HostException("l2.unexpected_shape", $"Acceleration structure blob ({blob.Length} bytes) ended at {what}.");

        public T[] Array<T>(uint n, string what) where T : struct
        {
            if ((long)n * ActiveResources.Size<T>() > p.BytesRemaining)
                throw new HostException("l2.unexpected_shape", $"Acceleration structure blob ({blob.Length} bytes) is too short for {n} x {what}.");
            var arr = new T[n];
            if (n > 0 && !p.ParseStructArray(arr)) throw new HostException("l2.unexpected_shape", $"{what} did not parse.");
            return arr;
        }

        public byte[] Bytes(uint n, string what)
        {
            if (n > p.BytesRemaining) throw new HostException("l2.unexpected_shape", $"Acceleration structure blob ({blob.Length} bytes) is too short for {n} bytes of {what}.");
            var b = new byte[n];
            if (n > 0 && !p.ReadByteArray(b)) throw new HostException("l2.unexpected_shape", $"{what} did not read.");
            return b;
        }
    }

    internal static JsonObject Parse(byte[] blob, int maxInstances, int maxGeometries, int maxVertices, string? artifactDir)
    {
        var r = new Reader(blob);
        var type = r.Struct<PixAccelerationStructureType>("type");
        var instances = r.Array<PixRaytracingInstanceDesc>(r.Struct<uint>("instance count"), "PixRaytracingInstanceDesc");

        uint nClas = r.Struct<uint>("CLAS count");
        var clas = new JsonArray();
        for (uint i = 0; i < nClas; i++)
        {
            var d = r.Struct<PixRaytracingCLASDesc>("CLAS desc");
            var data = r.Bytes(r.Struct<uint>("CLAS data size"), "CLAS data");
            long vm = r.Struct<long>("CLAS size in video memory");
            clas.Add(new JsonObject { ["index"] = i, ["clusterId"] = d.ClusterID, ["triangleCount"] = d.TriangleCount, ["vertexCount"] = d.VertexCount, ["dataBytes"] = data.Length, ["sizeInVideoMemory"] = vm });
        }

        uint nCblas = r.Struct<uint>("clustered BLAS count");
        var cblas = new JsonArray();
        for (uint i = 0; i < nCblas; i++)
        {
            var idx = r.Array<long>(r.Struct<uint>("clustered BLAS CLAS count"), "CLAS index");
            long vm = r.Struct<long>("clustered BLAS size in video memory");
            cblas.Add(new JsonObject { ["index"] = i, ["clasIndices"] = new JsonArray(idx.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray()), ["sizeInVideoMemory"] = vm });
        }

        uint nBlas = r.Struct<uint>("BLAS count");
        var blasList = new JsonArray();
        for (uint k = 0; k < nBlas; k++)
        {
            var geoms = r.Array<PixRaytracingGeometryDesc>(r.Struct<uint>("geometry count"), "PixRaytracingGeometryDesc");
            var data = r.Bytes(r.Struct<uint>("geometry data size"), "geometry data");
            var transforms = r.Array<PixRaytracingTransform3x4>(r.Struct<uint>("transform count"), "PixRaytracingTransform3x4");
            var aabbs = r.Array<PixRaytracingAABB>(r.Struct<uint>("AABB count"), "PixRaytracingAABB");
            long vm = r.Struct<long>("BLAS size in video memory");
            JsonObject? artifact = null;
            if (artifactDir != null && data.Length > 0)
            {
                Directory.CreateDirectory(artifactDir);
                string path = Path.Combine(artifactDir, $"blas{k}-geometry-data.bin");
                File.WriteAllBytes(path, data);
                artifact = new JsonObject { ["path"] = path, ["bytes"] = data.Length, ["sha256"] = Convert.ToHexString(SHA256.HashData(data)) };
            }
            var geometries = new JsonArray();
            for (int g = 0; g < geoms.Length && g < maxGeometries; g++) geometries.Add(Geometry(g, geoms[g], data, maxVertices));
            blasList.Add(new JsonObject
            {
                ["index"] = k,
                ["instanceCount"] = instances.Count(x => x.BLASIndex == k),
                ["geometries"] = new JsonObject { ["total"] = geoms.Length, ["returned"] = geometries.Count, ["truncated"] = geoms.Length > geometries.Count, ["items"] = geometries },
                ["geometryDataBytes"] = data.Length,
                ["geometryData"] = artifact,
                ["transforms"] = new JsonArray(transforms.Select(t => (JsonNode)Floats(t.m)).ToArray()),
                ["aabbs"] = new JsonObject { ["total"] = aabbs.Length, ["items"] = new JsonArray(aabbs.Take(maxGeometries).Select(a => (JsonNode)new JsonArray(a.minX, a.minY, a.minZ, a.maxX, a.maxY, a.maxZ)).ToArray()) },
                ["sizeInVideoMemory"] = vm,
            });
        }

        uint nOmm = r.Struct<uint>("OMM array count");
        var omm = new JsonArray();
        for (uint i = 0; i < nOmm; i++)
        {
            var descs = r.Array<PixRaytracingOpacityMicromapDesc>(r.Struct<uint>("OMM desc count"), "PixRaytracingOpacityMicromapDesc");
            var data = r.Bytes(r.Struct<uint>("OMM data size"), "OMM data");
            ulong size = r.Struct<ulong>("OMM array size");
            omm.Add(new JsonObject { ["index"] = i, ["micromapCount"] = descs.Length, ["dataBytes"] = data.Length, ["size"] = size });
        }

        uint nPart = r.Struct<uint>("partition count");
        var partitions = new JsonArray();
        for (uint i = 0; i < nPart; i++)
        {
            var tr = r.Array<float>(3, "partition translation");
            uint count = r.Struct<uint>("partition instance count");
            partitions.Add(new JsonObject { ["index"] = i, ["translation"] = Floats(tr), ["instanceCount"] = count });
        }
        if (r.Remaining != 0)
            throw new HostException("l2.unexpected_shape", $"Acceleration structure blob is {blob.Length} bytes; {r.Remaining} bytes remain after the parsed layout.");

        var inst = new JsonArray();
        for (int i = 0; i < instances.Length && i < maxInstances; i++)
        {
            var x = instances[i];
            inst.Add(new JsonObject
            {
                ["index"] = i,
                ["transform3x4"] = Floats(x.Transform),
                ["instanceId"] = x.InstanceID,
                ["instanceMask"] = x.InstanceMask,
                ["instanceContributionToHitGroupIndex"] = x.InstanceContributionToHitGroupIndex,
                ["flags"] = InstanceFlags(x.Flags),
                ["flagsRaw"] = x.Flags,
                ["blasIndex"] = x.BLASIndex < 0 ? null : x.BLASIndex,
                ["clusteredBlasIndex"] = x.ClusteredBLASIndex < 0 ? null : x.ClusteredBLASIndex,
                ["partitionIndex"] = x.PartitionIndex < 0 ? null : x.PartitionIndex,
            });
        }
        return new JsonObject
        {
            ["type"] = ActiveResources.Name(type, "PIX_ACCELERATION_STRUCTURE_TYPE_"),
            ["instances"] = new JsonObject { ["total"] = instances.Length, ["returned"] = inst.Count, ["truncated"] = instances.Length > inst.Count, ["items"] = inst },
            ["bottomLevel"] = new JsonObject { ["total"] = nBlas, ["items"] = blasList },
            ["clusters"] = new JsonObject { ["total"] = nClas, ["items"] = clas },
            ["clusteredBottomLevel"] = new JsonObject { ["total"] = nCblas, ["items"] = cblas },
            ["opacityMicromapArrays"] = new JsonObject { ["total"] = nOmm, ["items"] = omm },
            ["partitions"] = new JsonObject { ["total"] = nPart, ["items"] = partitions },
        };
    }

    private static JsonArray Floats(float[]? v) => new((v ?? System.Array.Empty<float>()).Select(f => (JsonNode)JsonValue.Create((double)f)!).ToArray());

    private static JsonArray InstanceFlags(uint f)
    {
        var names = new List<string>();
        if ((f & 1) != 0) names.Add("TRIANGLE_CULL_DISABLE");
        if ((f & 2) != 0) names.Add("TRIANGLE_FRONT_COUNTERCLOCKWISE");
        if ((f & 4) != 0) names.Add("FORCE_OPAQUE");
        if ((f & 8) != 0) names.Add("FORCE_NON_OPAQUE");
        if ((f & 16) != 0) names.Add("FORCE_OMM_2_STATE");
        if ((f & 32) != 0) names.Add("DISABLE_OMMS");
        if ((f & ~63u) != 0) names.Add($"0x{f & ~63u:X}");
        return new JsonArray(names.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray());
    }

    private static JsonObject Geometry(int index, PixRaytracingGeometryDesc g, byte[] data, int maxVertices)
    {
        var o = new JsonObject
        {
            ["index"] = index,
            ["type"] = ActiveResources.Name(g.Type, "PIX_RAYTRACING_GEOMETRY_TYPE_"),
            ["flags"] = ActiveResources.Name(g.Flags, "PIX_RAYTRACING_GEOMETRY_FLAGS_"),
        };
        if (g.Type == PixRaytracingGeometryType.PIX_RAYTRACING_GEOMETRY_TYPE_AABBS)
        {
            var a = g.Data.AABBs;
            o["aabbs"] = new JsonObject { ["count"] = a.AABBCount, ["startIndex"] = a.AABBsStartIndex, ["strideInBytes"] = a.AABBsStrideInBytes, ["dataOffset"] = a.AABBsVertexDataOffset };
            return o;
        }
        var t = g.Data.TrianglesDesc;
        o["triangles"] = new JsonObject
        {
            ["transform3x4Index"] = t.Transform3x4Index < 0 ? null : t.Transform3x4Index,
            ["indexFormat"] = DxgiName(t.IndexFormat),
            ["vertexFormat"] = DxgiName(t.VertexFormat),
            ["indexCount"] = t.IndexCount,
            ["vertexCount"] = t.VertexCount,
            ["indexDataOffset"] = t.IndexBufferDataOffset < 0 ? null : t.IndexBufferDataOffset,
            ["vertexDataOffset"] = t.VertexBufferDataOffset < 0 ? null : t.VertexBufferDataOffset,
            ["vertexStrideInBytes"] = t.VertexBufferStrideInBytes,
        };
        int comps = t.VertexFormat switch { DxgiR32G32B32Float => 3, DxgiR32G32Float => 2, DxgiR32G32B32A32Float => 4, _ => 0 };
        if (t.VertexBufferDataOffset >= 0 && comps > 0)
        {
            var verts = new JsonArray();
            ulong stride = t.VertexBufferStrideInBytes;
            for (uint v = 0; v < t.VertexCount && v < maxVertices; v++)
            {
                long off = t.VertexBufferDataOffset + (long)(v * stride);
                if (off < 0 || off + comps * 4 > data.Length) { verts.Add(new JsonObject { ["error"] = "vertex outside geometry data" }); break; }
                verts.Add(new JsonArray(Enumerable.Range(0, comps).Select(c => (JsonNode)JsonValue.Create((double)BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan((int)off + 4 * c)))!).ToArray()));
            }
            o["vertices"] = new JsonObject { ["total"] = t.VertexCount, ["returned"] = verts.Count, ["truncated"] = t.VertexCount > verts.Count, ["items"] = verts };
        }
        else if (t.VertexBufferDataOffset >= 0)
        {
            o["vertices"] = new JsonObject { ["error"] = "decode.unsupported_format", ["format"] = DxgiName(t.VertexFormat) };
        }
        int istride = t.IndexFormat switch { DxgiR16Uint => 2, DxgiR32Uint => 4, _ => 0 };
        if (t.IndexBufferDataOffset >= 0 && istride > 0)
        {
            var idx = new JsonArray();
            for (uint i = 0; i < t.IndexCount && i < maxVertices * 3L; i++)
            {
                long off = t.IndexBufferDataOffset + i * istride;
                if (off + istride > data.Length) { idx.Add(new JsonObject { ["error"] = "index outside geometry data" }); break; }
                idx.Add(istride == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)off)) : (long)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)off)));
            }
            o["indices"] = new JsonObject { ["total"] = t.IndexCount, ["returned"] = idx.Count, ["truncated"] = t.IndexCount > idx.Count, ["items"] = idx };
        }
        return o;
    }

    private static string DxgiName(uint format) => format switch
    {
        0 => "DXGI_FORMAT_UNKNOWN",
        DxgiR32G32B32A32Float => "DXGI_FORMAT_R32G32B32A32_FLOAT",
        DxgiR32G32B32Float => "DXGI_FORMAT_R32G32B32_FLOAT",
        DxgiR32G32Float => "DXGI_FORMAT_R32G32_FLOAT",
        DxgiR32Uint => "DXGI_FORMAT_R32_UINT",
        DxgiR16Uint => "DXGI_FORMAT_R16_UINT",
        10 => "DXGI_FORMAT_R16G16B16A16_FLOAT",
        34 => "DXGI_FORMAT_R16G16_FLOAT",
        13 => "DXGI_FORMAT_R16G16B16A16_SNORM",
        37 => "DXGI_FORMAT_R16G16_SNORM",
        _ => $"DXGI_FORMAT({format})",
    };
}
