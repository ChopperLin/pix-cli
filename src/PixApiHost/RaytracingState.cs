using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension;
using Microsoft.PIX.Extension.GpuCapture;
using Microsoft.PIX.Extension.GpuCapture.Resources;

namespace PixApiHost;

/// <summary>
/// G6.2: raytracing program state at one DispatchRays (static capture document unless
/// request.replay): global root signature, the shaders PIX lists for the raytracing pipeline, and
/// per stage (ray generation, miss, hit group, callable) the shader table PIX resolved for the
/// call: record count, each record's export name and local root signature, the table's raw bytes
/// and the resource that holds it. Raw bytes are returned in full up to request.maxTableBytes and
/// cut into records only when the size divides evenly by the count (otherwise the split is an
/// explicit "unknown"); every failing getter is an explicit {"error", "hresult"} object.
/// </summary>
internal static class RaytracingState
{
    private static readonly (string Name, PIX_RAYTRACING_PIPELINE_STAGE Stage)[] Stages =
    {
        ("rayGeneration", PIX_RAYTRACING_PIPELINE_STAGE.PIX_RAYTRACING_PIPELINE_STAGE_RAYGEN),
        ("miss", PIX_RAYTRACING_PIPELINE_STAGE.PIX_RAYTRACING_PIPELINE_STAGE_MISS),
        ("hitGroup", PIX_RAYTRACING_PIPELINE_STAGE.PIX_RAYTRACING_PIPELINE_STAGE_HITGROUP),
        ("callable", PIX_RAYTRACING_PIPELINE_STAGE.PIX_RAYTRACING_PIPELINE_STAGE_CALLABLE),
    };

    /// <summary>D3D12_SHADER_IDENTIFIER_SIZE_IN_BYTES: every shader record starts with the identifier.</summary>
    private const int ShaderIdentifierBytes = 32;

    public static JsonObject Get(IPixGpuCaptureDocument doc, IReadOnlyList<IPixGpuCaptureQueueInfo> queues, JsonObject request)
    {
        uint queueId = request["queueId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.queueId is required.");
        uint index = request["index"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.index is required.");
        string? expectName = request["expectName"]?.GetValue<string>();
        int maxTableBytes = request["maxTableBytes"]?.GetValue<int>() ?? 64 * 1024;
        int maxRecords = request["maxRecords"]?.GetValue<int>() ?? 256;

        var queue = queues.FirstOrDefault(q => q.GetId() == queueId)
            ?? throw new HostException("queue.not_found", $"No queue with id {queueId}.");
        if (queue.GetType() == PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU)
            throw new HostException("queue.unsupported", "Raytracing state on the CPU timeline queue is not supported.");
        if (index >= queue.GetEventCount())
            throw new HostException("event.not_found", $"Queue {queueId} has {queue.GetEventCount()} events; index {index} is out of range.");
        var e = PixApiExtensionsGpuCapture.GetEvent(queue, index);
        string? name = e.Name.ToString();
        if (e.Index != index) throw new HostException("api.inconsistent", $"GetEvent({index}) returned Index {e.Index}.");
        if (expectName != null && expectName != name)
            throw new HostException("event.name_mismatch", $"Event {index} is '{name}', not '{expectName}'.");

        bool replay = request["replay"]?.GetValue<bool>() ?? false;
        using AnalysisSession? session = replay ? AnalysisSession.Start(doc, request) : null;

        IPixProgramState state;
        try { state = PixApiExtensionsGpuCapture.GetProgramState(doc, ref e); }
        catch (COMException ex)
        {
            throw new HostException("state.unavailable", $"PIX has no program state for event {index} '{name}' (0x{ex.HResult:X8}).",
                new JsonObject { ["hresult"] = $"0x{ex.HResult:X8}" });
        }
        D3D12_PROGRAM_TYPE? programType;
        try { programType = PixApiExtensionsGpuCaptureResources.GetGpuProgramType(state); }
        catch (COMException) { programType = null; }
        if (programType == null)
            throw new HostException("state.unavailable", $"No GPU program is bound at event {index} '{name}'.");
        if (programType != D3D12_PROGRAM_TYPE.D3D12_PROGRAM_TYPE_RAYTRACING_PIPELINE)
            throw new HostException("state.not_raytracing", $"The program at event {index} '{name}' is {programType}, not a raytracing pipeline.",
                new JsonObject { ["programType"] = programType.ToString() });

        IPixRaytracingPipeline pipeline;
        try { pipeline = PixApiExtensionsGpuCaptureResources.GetGpuProgram<IPixRaytracingPipeline>(state); }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            throw new HostException("state.unavailable", $"PIX reports a raytracing pipeline at event {index} but returns no IPixRaytracingPipeline: {ex.Message}",
                new JsonObject { ["hresult"] = $"0x{ex.HResult:X8}" });
        }

        var result = new JsonObject
        {
            ["event"] = new JsonObject { ["index"] = index, ["name"] = name, ["globalId"] = e.GpuId == 0xFFFFFFFF ? null : e.GpuId, ["apiCallData"] = e.ApiCallData.ToString() },
            ["programType"] = programType.ToString(),
            ["replayed"] = replay,
            ["globalRootSignature"] = ProgramState.Section(() => ProgramState.RootSignature(PixApiExtensionsGpuCaptureResources.GetGlobalRootSignature(pipeline))),
            ["shaders"] = ProgramState.Section(() => Shaders(pipeline)),
        };
        var tables = new JsonObject();
        foreach (var (stageName, stage) in Stages)
            tables[stageName] = ProgramState.Section(() => Table(pipeline, stage, maxTableBytes, maxRecords));
        result["shaderTables"] = tables;
        if (session != null) result["analysis"] = session.Report.DeepClone();
        return result;
    }

    private static JsonNode Shaders(IPixGpuProgram program)
    {
        var shaders = PixApiExtensionsGpuCaptureResources.GetShaders(program);
        var arr = new JsonArray();
        ulong n = shaders.GetCount();
        for (ulong i = 0; i < n; i++)
        {
            var s = PixApiExtensions.Get<IPixShader>(shaders, i);
            arr.Add(new JsonObject
            {
                ["shaderId"] = Convert.ToUInt64(s.GetId()),
                ["stage"] = s.GetStage().ToString(),
                ["entryPoint"] = s.GetEntryPoint().ToString(),
                ["target"] = s.GetTarget().ToString(),
                ["sizeBytes"] = s.GetSize(),
            });
        }
        return new JsonObject { ["count"] = n, ["items"] = arr };
    }

    private static unsafe JsonNode Table(IPixRaytracingPipeline pipeline, PIX_RAYTRACING_PIPELINE_STAGE stage, int maxTableBytes, int maxRecords)
    {
        object tableObj;
        try
        {
            Guid iid = typeof(IPixShaderTable).GUID;
            pipeline.GetShaderTable(stage, &iid, out tableObj);
        }
        catch (COMException ex)
        {
            return new JsonObject { ["state"] = "unavailable", ["error"] = "GetShaderTable failed", ["hresult"] = $"0x{ex.HResult:X8}" };
        }
        if (tableObj is not IPixShaderTable table)
            return new JsonObject { ["state"] = "absent", ["note"] = "GetShaderTable succeeded without a table object." };

        uint count = table.GetRecordCount();
        var o = new JsonObject { ["state"] = "present", ["recordCount"] = count };
        // U5: a shader table placed by address into a heap comes back as the ID3D12Heap (the
        // IPixD3D12Resource cast threw InvalidCastException on DLSSRR-ON); ask for any API object.
        o["resource"] = ProgramState.Section(() =>
        {
            Guid iid = typeof(IPixD3D12ApiObject).GUID;
            table.GetD3D12Resource(&iid, out object obj);
            return ProgramState.BackingObject(obj);
        });

        byte[]? raw = null;
        try
        {
            byte* data = null;
            nuint size = 0;
            table.GetRawBytes(&data, ref size);
            raw = new byte[(int)size];
            if (size != 0) Marshal.Copy((nint)data, raw, 0, (int)size);
            o["rawBytes"] = new JsonObject
            {
                ["size"] = raw.Length,
                ["sha256"] = Convert.ToHexString(SHA256.HashData(raw)),
                ["hex"] = raw.Length <= maxTableBytes ? Convert.ToHexString(raw) : null,
                ["truncated"] = raw.Length > maxTableBytes,
            };
        }
        catch (COMException ex)
        {
            o["rawBytes"] = new JsonObject { ["error"] = "GetRawBytes failed", ["hresult"] = $"0x{ex.HResult:X8}" };
        }

        // Records are equal-stride slices of the raw bytes only when the size divides evenly.
        int? stride = raw != null && count > 0 && raw.Length % count == 0 ? raw.Length / (int)count : null;
        o["recordStride"] = stride != null ? stride : new JsonObject { ["state"] = "unknown", ["note"] = "raw byte size is not a multiple of the record count" };
        var records = new JsonArray();
        for (uint i = 0; i < count && i < maxRecords; i++)
        {
            uint ri = i;
            records.Add(ProgramState.Section(() =>
            {
                var rec = PixApiExtensionsGpuCaptureResources.GetShaderRecord(table, ri);
                var j = new JsonObject { ["index"] = ri, ["exportName"] = rec.GetExportName().ToString() };
                JsonNode? local;
                try
                {
                    Guid rsIid = typeof(IPixRootSignature).GUID;
                    rec.GetLocalRootSignature(&rsIid, out object rs);
                    local = rs is IPixRootSignature prs ? ProgramState.RootSignature(prs) : null;
                    j["localRootSignature"] = local ?? new JsonObject { ["state"] = "absent" };
                }
                catch (COMException ex)
                {
                    j["localRootSignature"] = new JsonObject { ["state"] = "absent", ["hresult"] = $"0x{ex.HResult:X8}" };
                }
                if (stride is int s && raw != null && s >= ShaderIdentifierBytes)
                {
                    var slice = raw.AsSpan((int)ri * s, s);
                    j["shaderIdentifierHex"] = Convert.ToHexString(slice[..ShaderIdentifierBytes]);
                    j["rootArgumentsHex"] = Convert.ToHexString(slice[ShaderIdentifierBytes..]);
                }
                return j;
            }));
        }
        o["records"] = new JsonObject { ["total"] = count, ["returned"] = records.Count, ["truncated"] = count > records.Count, ["items"] = records };
        return o;
    }
}
