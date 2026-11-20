using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension;
using Microsoft.PIX.Extension.GpuCapture;
using Microsoft.PIX.Extension.GpuCapture.Resources;

namespace PixApiHost;

/// <summary>
/// G6.4 (official part): program state at one DispatchGraph from the static capture document:
/// program type, global root signature and the shaders PIX lists for the work graph program, plus
/// the state object description when PIX's program object also exposes IPixStateObject
/// (subobject types in order; contents of subobjects PIX does not project stay "unknown").
/// Node information (the GUI's Work Graph Nodes view) is not in the PIX API; see the L2 atom.
/// </summary>
internal static class WorkGraphState
{
    public static unsafe JsonObject Get(IPixGpuCaptureDocument doc, IReadOnlyList<IPixGpuCaptureQueueInfo> queues, JsonObject request)
    {
        uint queueId = request["queueId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.queueId is required.");
        uint index = request["index"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.index is required.");
        string? expectName = request["expectName"]?.GetValue<string>();
        var queue = queues.FirstOrDefault(q => q.GetId() == queueId)
            ?? throw new HostException("queue.not_found", $"No queue with id {queueId}.");
        if (queue.GetType() == PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU)
            throw new HostException("queue.unsupported", "Work graph state on the CPU timeline queue is not supported.");
        if (index >= queue.GetEventCount())
            throw new HostException("event.not_found", $"Queue {queueId} has {queue.GetEventCount()} events; index {index} is out of range.");
        var e = PixApiExtensionsGpuCapture.GetEvent(queue, index);
        string? name = e.Name.ToString();
        if (e.Index != index) throw new HostException("api.inconsistent", $"GetEvent({index}) returned Index {e.Index}.");
        if (expectName != null && expectName != name)
            throw new HostException("event.name_mismatch", $"Event {index} is '{name}', not '{expectName}'.");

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
        if (programType != D3D12_PROGRAM_TYPE.D3D12_PROGRAM_TYPE_WORK_GRAPH)
            throw new HostException("state.not_work_graph", $"The program at event {index} '{name}' is {programType}, not a work graph.",
                new JsonObject { ["programType"] = programType.ToString() });

        IPixGpuProgram program;
        try { program = PixApiExtensionsGpuCaptureResources.GetGpuProgram<IPixGpuProgram>(state); }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            throw new HostException("state.unavailable", $"PIX reports a work graph at event {index} but returns no IPixGpuProgram: {ex.Message}",
                new JsonObject { ["hresult"] = $"0x{ex.HResult:X8}" });
        }

        var result = new JsonObject
        {
            ["event"] = new JsonObject { ["index"] = index, ["name"] = name, ["globalId"] = e.GpuId == 0xFFFFFFFF ? null : e.GpuId },
            ["programType"] = programType.ToString(),
            ["globalRootSignature"] = ProgramState.Section(() => ProgramState.RootSignature(PixApiExtensionsGpuCaptureResources.GetGlobalRootSignature(program))),
            ["shaders"] = ProgramState.Section(() => Shaders(program)),
        };
        result["stateObject"] = program is IPixStateObject so
            ? ProgramState.Section(() => StateObject(so))
            : new JsonObject { ["state"] = "unavailable", ["note"] = "The PIX API's work graph program object does not expose IPixStateObject." };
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
            });
        }
        return new JsonObject { ["count"] = n, ["items"] = arr };
    }

    private static unsafe JsonNode StateObject(IPixStateObject so)
    {
        var descs = new JsonArray();
        uint n = so.GetDescCount();
        for (uint i = 0; i < n && i < 16; i++)
        {
            var d = PixApiExtensionsGpuCaptureResources.GetStateObjectDesc(so, i);
            var subs = new JsonArray();
            for (uint k = 0; k < d.SubobjectCount && k < 256; k++)
                subs.Add(new JsonObject { ["index"] = k, ["type"] = d.Subobjects[k].Type.ToString(), ["descProjected"] = d.Subobjects[k].pDesc != null });
            descs.Add(new JsonObject { ["index"] = i, ["type"] = d.Type.ToString(), ["subobjectCount"] = d.SubobjectCount, ["subobjects"] = subs });
        }
        return new JsonObject { ["apiObjectId"] = (ulong)so.GetApiObjectId(), ["name"] = so.GetName().ToString(), ["descCount"] = n, ["descs"] = descs };
    }
}
