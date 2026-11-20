using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.PIX;
using Microsoft.PIX.Extension;
using Microsoft.PIX.Extension.GpuCapture;
using Microsoft.PIX.Extension.GpuCapture.Resources;
using Microsoft.PIX.Extension.ShaderProfiling;
using Microsoft.PIX.Extension.ShaderProfiling.Types;

namespace PixApiHost;

/// <summary>
/// S1: PIX's Shader Analysis document for the pipeline bound at one event, through the official
/// shader-profiling API: IPixFactory::OpenShaderProfilingDocument → GetAdapters (PIX's offline
/// compiler adapters) → PixShaderProfilingPipelineDesc.Create(pipeline type, captured PSO) →
/// CompilePipelineState with no source shaders (the SDK then compiles the PSO's IL bytecode with the
/// adapter's backend compiler only) → IPixShaderProfilingStaticResult: ISA by basic block,
/// registers and their allocation per register type, instruction categories and types.
/// Effectful: runs an offline compiler; nothing is saved (no .pixse). No replay.
/// </summary>
internal static class ShaderAnalysis
{
    private const uint None = 0xFFFFFFFF;

    public static JsonObject Get(IPixGpuCaptureDocument doc, List<IPixGpuCaptureQueueInfo> queues, JsonObject request)
    {
        uint queueId = request["queueId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.queueId is required.");
        uint index = request["index"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.index is required.");
        string? adapterFilter = request["adapter"]?.GetValue<string>();
        // Compiling is effectful (offline compiler run) and per adapter: only for an explicit adapter.
        bool compile = adapterFilter != null;
        int maxCompilations = request["maxCompilations"]?.GetValue<int>() ?? 1;
        int maxInstructions = request["maxInstructions"]?.GetValue<int>() ?? 256;

        var factory = PixApiExtensions.PixCreateFactory<IPixFactory>();
        var profiling = PixApiExtensionsShaderProfiling.OpenShaderProfilingDocument(factory);
        var adapters = PixApiExtensionsShaderProfiling.GetAdapters(profiling);
        var adapterList = new JsonArray(adapters.Select(a => (JsonNode)AdapterJson(a)).ToArray());
        var result = new JsonObject { ["adapters"] = adapterList };

        var queue = queues.FirstOrDefault(q => q.GetId() == queueId) ?? throw new HostException("queue.not_found", $"No queue with id {queueId}.");
        if (index >= queue.GetEventCount()) throw new HostException("event.not_found", $"Index {index} is out of range.");
        var e = PixApiExtensionsGpuCapture.GetEvent(queue, index);
        string name = e.Name.ToString();
        if (request["expectName"]?.GetValue<string>() is { } expected && expected != name)
            throw new HostException("event.name_mismatch", $"Event {index} is '{name}', not '{expected}'.");
        result["event"] = new JsonObject { ["index"] = index, ["name"] = name, ["globalId"] = e.GpuId == None ? null : e.GpuId };

        IPixGenericPipeline pipeline;
        try
        {
            var state = PixApiExtensionsGpuCapture.GetProgramState(doc, ref e);
            pipeline = PixApiExtensionsGpuCaptureResources.GetGpuProgram<IPixGenericPipeline>(state);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            throw new HostException("state.unavailable", $"No pipeline state object is bound at event {index} '{name}' (shader analysis compiles PSOs, not state objects): {ex.Message}");
        }
        var pso = PixApiExtensionsGpuCaptureResources.GetPipelineState<IPixPipelineState>(pipeline);
        PIX_GENERIC_PIPELINE_TYPE pipelineType;
        unsafe { pipeline.GetPipelineType(&pipelineType); }
        result["pipeline"] = new JsonObject
        {
            ["apiObjectId"] = (ulong)pso.GetApiObjectId(),
            ["name"] = pso.GetName().ToString(),
            ["pipelineType"] = pipelineType.ToString(),
        };
        if (!compile) return result;

        var desc = PixShaderProfilingPipelineDesc.Create(pipelineType, (IPixD3D12ApiObject)pso);
        if (desc is not PixShaderProfilingPipelineState pipelineState)
            throw new HostException("state.unavailable", $"PIX built a {desc.GetType().Name} for this pipeline; only pipeline state streams compile.");
        result["pipeline"]!["shaderBytecodeStages"] = new JsonArray(pipelineState.GetShaderBytecodes().Select(kv => (JsonNode)new JsonObject { ["subobject"] = kv.Key.ToString(), ["bytes"] = kv.Value.Length }).ToArray());

        var compilations = new JsonArray();
        foreach (var adapter in adapters)
        {
            string adapterName = adapter.GetName().ToString() ?? "";
            if (!adapterName.Contains(adapterFilter!, StringComparison.OrdinalIgnoreCase)
                && !(adapter.GetFamilyName().ToString() ?? "").Contains(adapterFilter!, StringComparison.OrdinalIgnoreCase)) continue;
            if (compilations.Count >= maxCompilations) { result["compilationsTruncated"] = true; break; }
            var c = new JsonObject { ["adapter"] = adapterName, ["family"] = adapter.GetFamilyName().ToString() };
            var hr = PixApiExtensionsShaderProfiling.TryCompile(profiling, adapter, pipelineState, new List<PixShaderProfilingSourceShader>(), out var compilation);
            c["hresult"] = $"0x{hr.Value:X8}";
            if (compilation == null)
            {
                c["state"] = "failed";
                compilations.Add(c);
                continue;
            }
            c["succeeded"] = (bool)compilation.Succeeded();
            var output = new JsonObject();
            foreach (PIX_SHADER_STAGE stage in Enum.GetValues<PIX_SHADER_STAGE>())
            {
                try
                {
                    var lines = PixApiExtensionsShaderProfiling.GetCompilerOutput(compilation, stage);
                    if (lines.Count > 0) output[stage.ToString()] = new JsonArray(lines.Take(50).Select(l => (JsonNode)JsonValue.Create(l)!).ToArray());
                }
                catch (COMException) { }
            }
            c["compilerOutput"] = output;
            if (!(bool)compilation.Succeeded())
            {
                c["state"] = "failed";
                compilations.Add(c);
                continue;
            }
            c["state"] = "present";
            c["result"] = Static(PixApiExtensionsShaderProfiling.GetResult(compilation), maxInstructions);
            compilations.Add(c);
        }
        result["compilations"] = compilations;
        return result;
    }

    private static JsonObject AdapterJson(IPixShaderProfilingAdapter a)
    {
        string? version = null;
        try { unsafe { D3D12_VERSION_NUMBER v; a.GetCompilerVersion_StructReturn(&v); version = $"{v.Components.Major}.{v.Components.Minor}.{v.Components.Build}.{v.Components.Revision}"; } }
        catch (Exception ex) when (ex is COMException or NullReferenceException) { }
        return new JsonObject
        {
            ["id"] = (uint)a.GetId(),
            ["name"] = a.GetName().ToString(),
            ["description"] = a.GetDescription().ToString(),
            ["familyId"] = (uint)a.GetFamilyId(),
            ["family"] = a.GetFamilyName().ToString(),
            ["familyDisplayName"] = a.GetFamilyDisplayName().ToString(),
            ["vendor"] = a.GetVendorName().ToString(),
            ["vendorId"] = PixApiExtensionsShaderProfiling.GetVendorId(a).ToString(),
            ["compiler"] = a.GetCompilerName().ToString(),
            ["compilerVersion"] = version,
        };
    }

    private static JsonObject Static(IPixShaderProfilingStaticResult r, int maxInstructions)
    {
        var categories = PixApiExtensionsShaderProfiling.GetInstructionCategories(r);
        var types = PixApiExtensionsShaderProfiling.GetInstructionTypes(r);
        var registerTypes = PixApiExtensionsShaderProfiling.GetRegisterTypes(r);
        var shaders = new JsonArray();
        foreach (var s in PixApiExtensionsShaderProfiling.GetShaders(r))
        {
            var registers = PixApiExtensionsShaderProfiling.GetRegisters(s);
            var pressure = new JsonArray(registerTypes.Select(t => (JsonNode)new JsonObject
            {
                ["registerType"] = t.Name.ToString(),
                ["prefix"] = t.Prefix.ToString(),
                ["allocated"] = s.GetRegisterAllocatedCount(t.Id),
                ["named"] = registers.Count(x => x.Type == t.Id),
            }).ToArray());
            var blocks = new JsonArray();
            int emitted = 0, total = 0;
            foreach (var b in PixApiExtensionsShaderProfiling.GetBlocks(s))
            {
                var ins = PixApiExtensionsShaderProfiling.GetInstructions(b);
                var list = new JsonArray();
                foreach (var i in ins)
                {
                    total++;
                    string text = i.GetText().ToString() ?? "";
                    if (emitted >= maxInstructions) continue;
                    emitted++;
                    list.Add(new JsonObject
                    {
                        ["offset"] = i.GetOffsetBytes(),
                        ["sizeBytes"] = i.GetSizeBytes(),
                        ["text"] = text,
                        ["registersRead"] = i.GetRegisterReadCount(),
                        ["registersWritten"] = i.GetRegisterWrittenCount(),
                        ["registersLive"] = i.GetRegisterLiveCount(),
                        ["registersFreed"] = i.GetRegisterFreedCount(),
                        ["dependencies"] = i.GetDependencyCount(),
                    });
                }
                blocks.Add(new JsonObject
                {
                    ["id"] = (uint)b.GetId(),
                    ["name"] = b.GetName().ToString(),
                    ["predecessors"] = new JsonArray(PixApiExtensionsShaderProfiling.GetPredecessors(b).Select(x => (JsonNode)(uint)x).ToArray()),
                    ["successors"] = new JsonArray(PixApiExtensionsShaderProfiling.GetSuccessors(b).Select(x => (JsonNode)(uint)x).ToArray()),
                    ["registersLiveIn"] = b.GetRegisterLiveInCount(),
                    ["registersLiveOut"] = b.GetRegisterLiveOutCount(),
                    ["instructionCount"] = ins.Count,
                    ["instructions"] = list,
                });
            }
            shaders.Add(new JsonObject
            {
                ["stage"] = s.GetStage().ToString(),
                ["hash"] = Convert.ToHexString(PixApiExtensionsShaderProfiling.GetHash(s)),
                ["info"] = new JsonArray(PixApiExtensionsShaderProfiling.GetInfos(s).Select(x => (JsonNode)new JsonObject { ["name"] = x.Name.ToString(), ["value"] = x.Value.ToString() }).ToArray()),
                ["registerCount"] = registers.Count,
                ["registerPressure"] = pressure,
                ["blockCount"] = blocks.Count,
                ["instructionCount"] = total,
                ["instructionsReturned"] = emitted,
                ["instructionsTruncated"] = total > emitted,
                ["blocks"] = blocks,
            });
        }
        return new JsonObject
        {
            ["vendor"] = r.GetVendorName().ToString(),
            ["adapter"] = r.GetAdapterName().ToString(),
            ["family"] = r.GetAdapterFamily().ToString(),
            ["isaDocumentation"] = r.GetIsaDocumentationLink().ToString(),
            ["instructionCategories"] = new JsonArray(categories.Select(c => (JsonNode)new JsonObject { ["id"] = (uint)c.Id, ["name"] = c.Name.ToString(), ["description"] = c.Description.ToString() }).ToArray()),
            ["instructionTypes"] = new JsonArray(types.Select(t => (JsonNode)new JsonObject { ["id"] = (uint)t.Id, ["categoryId"] = (uint)t.Category, ["name"] = t.Name.ToString(), ["description"] = t.Description.ToString(), ["issueCycles"] = t.IssueCycles, ["executionCycles"] = t.ExecutionCycles }).ToArray()),
            ["instructionCategoryNote"] = "IPixShaderProfilingStaticInstruction exposes text, offset, size, registers, dependencies and comments but no category or type id (2610.28 SDK); categories and types are the adapter's catalog.",
            ["registerTypes"] = new JsonArray(registerTypes.Select(t => (JsonNode)new JsonObject { ["id"] = (uint)t.Id, ["name"] = t.Name.ToString(), ["prefix"] = t.Prefix.ToString() }).ToArray()),
            ["shaders"] = shaders,
        };
    }
}
