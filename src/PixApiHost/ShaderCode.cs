using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension;
using Microsoft.PIX.Extension.GpuCapture;
using Microsoft.PIX.Extension.GpuCapture.Resources;
using Microsoft.PIX.Extension.Shaders;

namespace PixApiHost;

/// <summary>
/// G2.6: code of the shaders bound at one event (static capture document, no replay):
/// for each shader and each requested PIX_SHADER_CODE_TYPE (SOURCE_CODE, IL, ISA), the nodes
/// PIX returns (e.g. one per source file) with their text. Every failing getter becomes an
/// explicit {"error", "hresult"} object; an empty node list is reported as "no nodes", not as code.
/// </summary>
internal static class ShaderCode
{
    public const int MaxCharsPerNode = 256 * 1024;
    private const uint None = 0xFFFFFFFF;

    private static readonly Dictionary<string, PIX_SHADER_CODE_TYPE> CodeTypes = new(StringComparer.Ordinal)
    {
        ["source"] = PIX_SHADER_CODE_TYPE.PIX_SHADER_CODE_TYPE_SOURCE_CODE,
        ["il"] = PIX_SHADER_CODE_TYPE.PIX_SHADER_CODE_TYPE_IL,
        ["isa"] = PIX_SHADER_CODE_TYPE.PIX_SHADER_CODE_TYPE_ISA,
    };

    public static JsonObject Get(IPixGpuCaptureDocument doc, JsonObject request)
    {
        uint queueId = request["queueId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.queueId is required.");
        uint index = request["index"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.index is required.");
        string? expectName = request["expectName"]?.GetValue<string>();
        string? stage = request["stage"]?.GetValue<string>()?.ToUpperInvariant();
        var codeTypes = (request["codeTypes"]?.AsArray().Select(c => c!.GetValue<string>()) ?? CodeTypes.Keys).ToList();
        if (codeTypes.FirstOrDefault(c => !CodeTypes.ContainsKey(c)) is { } bad)
            throw new HostException("host.usage", $"Unknown code type '{bad}'; use source, il, isa.");

        var queue = Queues(doc).FirstOrDefault(q => q.GetId() == queueId)
            ?? throw new HostException("queue.not_found", $"No queue with id {queueId}.");
        if (queue.GetType() == PIX_QUEUE_TYPE.PIX_QUEUE_TYPE_CPU)
            throw new HostException("queue.unsupported", "Shader code on the CPU timeline queue is not supported.");
        if (index >= queue.GetEventCount())
            throw new HostException("event.not_found", $"Queue {queueId} has {queue.GetEventCount()} events; index {index} is out of range.");

        var e = PixApiExtensionsGpuCapture.GetEvent(queue, index);
        string? name = e.Name.ToString();
        if (e.Index != index) throw new HostException("api.inconsistent", $"GetEvent({index}) returned Index {e.Index}.");
        if (expectName != null && expectName != name)
            throw new HostException("event.name_mismatch", $"Event {index} is '{name}', not '{expectName}'.");

        // On 2610.28 every GetNodes call on the static document fails with 0x8ABC0024 and the
        // shader's entry point/target are empty; with a running analysis the source is returned.
        // So "replay" (default true) starts an analysis first. It honours PIX's own
        // incompatibility verdict unless ignoreIncompatibilities is set.
        bool replay = request["replay"]?.GetValue<bool>() ?? true;
        bool ignoreIncompatible = request["ignoreIncompatibilities"]?.GetValue<bool>() ?? false;
        IPixGpuCaptureAnalysis? analysis = replay ? StartAnalysis(doc, ignoreIncompatible) : null;
        try {
        IPixProgramState state;
        try { state = PixApiExtensionsGpuCapture.GetProgramState(doc, ref e); }
        catch (COMException ex)
        {
            throw new HostException("state.unavailable", $"PIX has no program state for event {index} '{name}' (0x{ex.HResult:X8}).");
        }
        D3D12_PROGRAM_TYPE? programType;
        try { programType = PixApiExtensionsGpuCaptureResources.GetGpuProgramType(state); }
        catch (COMException) { programType = null; }
        if (programType == null)
            throw new HostException("state.unavailable", $"No GPU program is bound at event {index} '{name}'.");

        IPixGpuProgram program;
        try { program = PixApiExtensionsGpuCaptureResources.GetGpuProgram<IPixGpuProgram>(state); }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            throw new HostException("state.unavailable", $"No GPU program object at event {index}: {ex.Message}");
        }

        var shaders = PixApiExtensionsGpuCaptureResources.GetShaders(program);
        var list = new JsonArray();
        ulong n = shaders.GetCount();
        for (ulong i = 0; i < n; i++)
        {
            var s = PixApiExtensions.Get<IPixShader>(shaders, i);
            string stageName = s.GetStage().ToString();
            if (stage != null && stageName != "PIX_SHADER_STAGE_" + stage) continue;
            var o = new JsonObject
            {
                ["shaderId"] = Convert.ToUInt64(s.GetId()),
                ["stage"] = stageName,
                ["entryPoint"] = s.GetEntryPoint().ToString(),
                ["target"] = s.GetTarget().ToString(),
                ["sizeBytes"] = s.GetSize(),
                ["hash"] = Try(() => JsonValue.Create(Convert.ToHexString(PixApiExtensionsShaders.GetHash(s)))),
                ["pdbHashSizeBytes"] = Try(() => JsonValue.Create(s.GetPdbHashSizeBytes())),
            };
            var code = new JsonObject();
            foreach (var ct in codeTypes) code[ct] = Try(() => Nodes(s, CodeTypes[ct]));
            o["code"] = code;
            list.Add(o);
        }
        return new JsonObject
        {
            ["event"] = new JsonObject { ["index"] = index, ["name"] = name, ["globalId"] = e.GpuId == None ? null : e.GpuId },
            ["path"] = replay ? "analysis" : "static",
            ["programType"] = programType.ToString(),
            ["shaderCount"] = n,
            ["shaders"] = list,
            ["maxCharsPerNode"] = MaxCharsPerNode,
        };
        } finally { if (analysis != null) { try { analysis.StopAnalysis(); } catch (COMException) { } try { analysis.Disconnect(); } catch (COMException) { } } }
    }

    /// <summary>Local connection + StartAnalysis (a replay). Maps failures to explicit replay codes.</summary>
    private static IPixGpuCaptureAnalysis StartAnalysis(IPixGpuCaptureDocument doc, bool ignoreIncompatible)
    {
        var analysis = PixApiExtensionsGpuCapture.GetAnalysis(doc);
        var desc = Microsoft.PIX.Extension.DeviceConnection.PIX_CONNECTION_DESC.CreateLocal(default);
        try
        {
            Microsoft.PIX.Extension.GpuCapture.Analysis.PixApiExtensionsGpuCaptureAnalysis.Connect(analysis, desc, null!);
            var parameters = new PIX_ANALYSIS_PARAMS
            {
                Adapter = 0, // PIX_ADAPTER_ID_DEFAULT
                Flags = ignoreIncompatible ? PIX_ANALYSIS_FLAGS.PIX_ANALYSIS_FLAG_IGNORE_INCOMPATIBILITIES : PIX_ANALYSIS_FLAGS.PIX_ANALYSIS_FLAG_NONE,
            };
            Microsoft.PIX.Extension.GpuCapture.Analysis.PixApiExtensionsGpuCaptureAnalysis.StartAnalysis(analysis, parameters, null!, null!);
            return analysis;
        }
        catch (COMException ex)
        {
            try { analysis.Disconnect(); } catch (COMException) { }
            string code = (uint)ex.HResult == 0x8ABC006F ? "replay.incompatible_device"
                        : (uint)ex.HResult is 0x887A0005 or 0x887A0006 or 0x887A0007 ? "replay.device_removed"
                        : "replay.failed";
            throw new HostException(code, $"Analysis (replay) needed for shader code did not start (0x{ex.HResult:X8}).",
                new JsonObject { ["hresult"] = $"0x{ex.HResult:X8}" });
        }
    }

    private static JsonNode Nodes(IPixShader shader, PIX_SHADER_CODE_TYPE type)
    {
        var nodes = PixApiExtensionsShaders.GetNodes(shader, type);
        ulong count = nodes.GetCount();
        var arr = new JsonArray();
        for (ulong i = 0; i < count && i < 256; i++)
        {
            var node = PixApiExtensions.Get<IPixShaderNode>(nodes, i);
            var o = new JsonObject { ["nodeId"] = node.GetId(), ["name"] = node.GetName().ToString() };
            try
            {
                string text = PixApiExtensionsShaders.GetCode(node).GetString().ToString() ?? "";
                o["chars"] = text.Length;
                o["truncated"] = text.Length > MaxCharsPerNode;
                o["text"] = text.Length > MaxCharsPerNode ? text[..MaxCharsPerNode] : text;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                o["error"] = ex.GetType().Name + ": " + ex.Message;
                o["hresult"] = $"0x{ex.HResult:X8}";
            }
            arr.Add(o);
        }
        return new JsonObject
        {
            ["state"] = count == 0 ? "no_nodes" : "available",
            ["nodeCount"] = count,
            ["nodes"] = arr,
        };
    }

    private static JsonNode? Try(Func<JsonNode?> f)
    {
        try { return f(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new JsonObject { ["state"] = "error", ["error"] = ex.GetType().Name + ": " + ex.Message, ["hresult"] = $"0x{ex.HResult:X8}" };
        }
    }

    private static List<IPixGpuCaptureQueueInfo> Queues(IPixGpuCaptureDocument doc)
    {
        if (PixApiExtensionsGpuCapture.GetQueues(doc) is not IPixCollection c)
            throw new HostException("api.unexpected", "GetQueues did not return an IPixCollection.");
        var list = new List<IPixGpuCaptureQueueInfo>();
        for (ulong i = 0; i < c.GetCount(); i++) list.Add(PixApiExtensions.Get<IPixGpuCaptureQueueInfo>(c, i));
        return list;
    }
}
