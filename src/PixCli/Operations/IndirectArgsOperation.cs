using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PixCli.Captures;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G1.6: the argument and count buffers of one ExecuteIndirect, decoded per command signature.
/// Wrapper: the call's parameters (G1.2: command signature, max count, buffers and offsets), the
/// command signature description PIX lists for the object (G1.3 detail rows: stride, argument
/// descs), the bytes of both buffers immediately before the call from a replay (G3.4), decoded
/// here with the D3D12 argument layouts (minimal stand-in for G3.10's engine buffer format), and
/// cross-checked against PIX's own expansion of the call into the commands it executed.
/// </summary>
internal sealed partial class GpuIndirectArgsOperation : IOperation
{
    private const int MaxCommands = 4096;

    public OperationSpec Spec { get; } = new(
        "gpu.indirect-args",
        "ExecuteIndirect arguments of one call: command signature (stride, argument descs), count buffer value, every command's decoded arguments (draw / indexed draw / dispatch / mesh / root constants / views) with executed flag, cross-checked against PIX's expansion of the call into executed commands. Wrapper over gpu.event, gpu.object-inventory and gpu.resource (replay for the buffer bytes).",
        "wrapper", "launchesProcesses", GpuApi.Source,
        new[]
        {
            GpuPixtool.Capture, GlobalIdTarget.GlobalId, GlobalIdTarget.ExpectName,
            new ParameterSpec("max-commands", "int", false, $"Commands decoded (from the first); counts are exact. Max {MaxCommands}.", "256"),
            GpuReplayCheckOperation.Flags, GpuReplayCheckOperation.PowerState, GpuReplayCheckOperation.AdapterId, GpuPixtool.Timeout,
        },
        new[] { "G1.6" });

    [GeneratedRegex(@"obj#(\d+)")]
    private static partial Regex ObjRef();

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        int maxCommands = context.GetInt("max-commands", 256, 0, MaxCommands);
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var index = GpuL2.GlobalIdIndex(context, run);
        var ev = GlobalIdTarget.Resolve(context, run, index, "global-id", out uint gid);
        if (ev["name"]!.GetValue<string>() != "ExecuteIndirect")
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Global ID {gid} is '{ev["name"]}', not an ExecuteIndirect.");
        uint queueId = ev["queueId"]!.GetValue<uint>();
        int evIndex = ev["index"]!.GetValue<int>();

        // The call and PIX's expansion (its children) with their call data, in one request.
        var (_, events) = GpuApi.LoadEvents(context, run, queueId);
        var children = events.Where(e => e.Parent == evIndex).ToList();
        var detail = GpuApi.Request(context, run, "indirect-calls", new JsonObject
        {
            ["op"] = "gpu.queue-events", ["queueId"] = queueId, ["includeApiCallData"] = true,
            ["indices"] = new JsonArray(new[] { evIndex }.Concat(children.Select(c => c.Index)).Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()),
        })["events"]!.AsArray().ToDictionary(e => e!["index"]!.GetValue<int>(), e => e!.AsObject());
        var call = Params(detail[evIndex]["apiCallData"]?.GetValue<string>());
        if (detail[evIndex]["name"]?.GetValue<string>() != "ExecuteIndirect")
            throw new PixCliException(ErrorCodes.Internal, $"Event {evIndex} changed identity between host requests.");
        ulong signatureId = Obj(call, "pCommandSignature") ?? throw new PixCliException(ErrorCodes.StateUnavailable, "PIX's call data names no command signature.");
        ulong argBuffer = Obj(call, "pArgumentBuffer") ?? throw new PixCliException(ErrorCodes.StateUnavailable, "PIX's call data names no argument buffer.");
        ulong? countBuffer = Obj(call, "pCountBuffer");
        uint maxCount = U32(call, "MaxCommandCount");
        ulong argOffset = U64(call, "ArgumentBufferOffset"), countOffset = countBuffer == null ? 0 : U64(call, "CountBufferOffset");

        var inventory = GpuObjectInventoryOperation.Load(context, run, new[] { signatureId });
        var sigDetails = inventory["details"]?.AsArray().FirstOrDefault(d => d!["apiObjectId"]?.GetValue<ulong>() == signatureId)?["fields"]?.AsArray()
            ?? throw new PixCliException(ErrorCodes.StateUnavailable, $"PIX lists no details for command signature obj#{signatureId}.");
        var signature = ParseSignature(sigDetails);
        signature["apiObjectId"] = signatureId;
        signature["name"] = inventory["objects"]!.AsArray().FirstOrDefault(o => o!["apiObjectId"]!.GetValue<ulong>() == signatureId)?["name"]?.DeepClone();

        byte[] argBytes = Bytes(context, run, queueId, evIndex, argBuffer, "args");
        byte[]? countBytes = countBuffer == null ? null : Bytes(context, run, queueId, evIndex, countBuffer.Value, "count");
        uint? countValue = countBytes == null ? null
            : countOffset + 4 <= (ulong)countBytes.Length ? BinaryPrimitives.ReadUInt32LittleEndian(countBytes.AsSpan((int)countOffset)) : null;
        uint executed = countBuffer == null ? maxCount : Math.Min(maxCount, countValue ?? 0);

        var commands = Decode(argBytes, argOffset, signature, maxCount, executed, maxCommands);
        var expansion = CompareExpansion(children, detail, commands, executed);
        return new JsonObject
        {
            ["event"] = ev,
            ["call"] = new JsonObject
            {
                ["commandSignatureApiObjectId"] = signatureId,
                ["maxCommandCount"] = maxCount,
                ["argumentBuffer"] = new JsonObject { ["apiObjectId"] = argBuffer, ["offset"] = argOffset, ["bytes"] = argBytes.Length },
                ["countBuffer"] = countBuffer == null ? null : new JsonObject { ["apiObjectId"] = countBuffer, ["offset"] = countOffset, ["bytes"] = countBytes!.Length },
            },
            ["commandSignature"] = signature,
            ["count"] = new JsonObject
            {
                ["countBufferValue"] = countValue,
                ["executed"] = countBuffer != null && countValue == null ? null : executed,
                ["rule"] = countBuffer == null ? "no count buffer: MaxCommandCount commands" : "min(MaxCommandCount, count buffer value)",
            },
            ["commands"] = new JsonObject
            {
                ["total"] = maxCount,
                ["returned"] = commands.Count,
                ["truncated"] = commands.Count < maxCount,
                ["items"] = new JsonArray(commands.Select(c => (JsonNode)c).ToArray()),
            },
            ["pixExpansion"] = expansion,
            ["note"] = "Buffer bytes are PIX's replayed contents immediately before the call (gpu.resource); with --analysis-flags replay-argument-buffers PIX replays "
                + "with the replay-time argument buffers instead of the capture-time ones. Decoding uses the command signature PIX lists for the object and the "
                + "D3D12 argument layouts (arguments tightly packed in declaration order); commands past the executed count are decoded but marked executed=false. "
                + "pixExpansion compares each executed command with the call PIX expands it into (its children in the event list).",
        };
    }

    private static byte[] Bytes(OperationContext context, GpuPixtool.Run run, uint queueId, int index, ulong resource, string label)
    {
        var request = GpuReplayCheckOperation.AnalysisRequest(context, "gpu.resource-bytes");
        string path = Path.GetFullPath(Path.Combine(run.RunDirectory, $"indirect-{label}-obj{resource}.bin"));
        request["queueId"] = queueId;
        request["index"] = index;
        request["expectName"] = "ExecuteIndirect";
        request["apiObjectId"] = resource;
        request["beforeEvent"] = true;
        request["outPath"] = path;
        var data = GpuApi.Request(context, run, "indirect-" + label, request);
        if (data["kind"]?.GetValue<string>() != "buffer")
            throw new PixCliException(ErrorCodes.StateUnavailable, $"obj#{resource} is not a buffer ({data["kind"]}).");
        return File.ReadAllBytes(path);
    }

    private static JsonArray Params(string? xml) =>
        string.IsNullOrEmpty(xml) ? new JsonArray() : GpuEventOperation.ParseApiCall(xml)["parameters"]?.AsArray() ?? new JsonArray();

    private static string? Value(JsonArray p, string name) => p.FirstOrDefault(x => x!["name"]?.GetValue<string>() == name)?["value"]?.GetValue<string>();

    private static ulong? Obj(JsonArray p, string name) => Value(p, name) is { } v && ObjRef().Match(v) is { Success: true } m ? ulong.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;

    private static uint U32(JsonArray p, string name) => uint.TryParse(Value(p, name), out uint v) ? v
        : throw new PixCliException(ErrorCodes.StateUnavailable, $"PIX's call data has no integer {name}.");

    private static ulong U64(JsonArray p, string name) => ulong.TryParse(Value(p, name), out ulong v) ? v
        : throw new PixCliException(ErrorCodes.StateUnavailable, $"PIX's call data has no integer {name}.");

    /// <summary>PIX's detail rows for a command signature: Desc { ByteStride, NumArgumentDescs, NodeMask, ArgumentDesc[i] { Type, fields } }, Root Signature link.</summary>
    internal static JsonObject ParseSignature(JsonArray rows)
    {
        var o = new JsonObject();
        var args = new JsonArray();
        JsonObject? current = null;
        foreach (var r in rows)
        {
            int level = r!["level"]?.GetValue<int>() ?? 0;
            string name = r["name"]?.GetValue<string>() ?? "";
            string value = r["value"]?.GetValue<string>() ?? "";
            if (level == 1 && name == "Root Signature") o["rootSignatureApiObjectId"] = r["link"]?["apiObjectId"]?.DeepClone();
            else if (level == 2 && name.StartsWith("ArgumentDesc[", StringComparison.Ordinal)) args.Add(current = new JsonObject());
            else if (level == 2 && uint.TryParse(value, out uint v)) o[char.ToLowerInvariant(name[0]) + name[1..]] = v;
            else if (level == 3 && current != null) current[name == "Type" ? "type" : name] = uint.TryParse(value, out uint f) ? f : value;
        }
        o["argumentDescs"] = args;
        return o;
    }

    private static readonly Dictionary<string, string[]> Layouts = new(StringComparer.Ordinal)
    {
        ["DRAW"] = new[] { "VertexCountPerInstance", "InstanceCount", "StartVertexLocation", "StartInstanceLocation" },
        ["DRAW_INDEXED"] = new[] { "IndexCountPerInstance", "InstanceCount", "StartIndexLocation", "BaseVertexLocation:i", "StartInstanceLocation" },
        ["DISPATCH"] = new[] { "ThreadGroupCountX", "ThreadGroupCountY", "ThreadGroupCountZ" },
        ["DISPATCH_MESH"] = new[] { "ThreadGroupCountX", "ThreadGroupCountY", "ThreadGroupCountZ" },
        ["VERTEX_BUFFER_VIEW"] = new[] { "BufferLocation:q", "SizeInBytes", "StrideInBytes" },
        ["INDEX_BUFFER_VIEW"] = new[] { "BufferLocation:q", "SizeInBytes", "Format" },
        ["CONSTANT_BUFFER_VIEW"] = new[] { "BufferLocation:q" },
        ["SHADER_RESOURCE_VIEW"] = new[] { "BufferLocation:q" },
        ["UNORDERED_ACCESS_VIEW"] = new[] { "BufferLocation:q" },
    };

    internal static List<JsonObject> Decode(byte[] bytes, ulong offset, JsonObject signature, uint maxCount, uint executed, int maxCommands)
    {
        uint stride = signature["byteStride"]?.GetValue<uint>() ?? 0;
        var descs = signature["argumentDescs"]!.AsArray().Select(a => a!.AsObject()).ToList();
        var list = new List<JsonObject>();
        for (uint k = 0; k < maxCount && k < maxCommands; k++)
        {
            ulong start = offset + (ulong)k * stride;
            var cmd = new JsonObject { ["command"] = k, ["executed"] = k < executed, ["byteOffset"] = start };
            var args = new JsonArray();
            ulong at = start;
            foreach (var d in descs)
            {
                string type = d["type"]?.ToString() ?? "";
                var a = new JsonObject { ["type"] = type };
                if (type == "CONSTANT")
                {
                    uint n = d["Num32BitValuesToSet"]?.GetValue<uint>() ?? 0;
                    a["rootParameterIndex"] = d["RootParameterIndex"]?.DeepClone();
                    a["destOffsetIn32BitValues"] = d["DestOffsetIn32BitValues"]?.DeepClone();
                    if (at + 4 * n > (ulong)bytes.Length) { a["error"] = "argument buffer ends before this argument"; args.Add(a); break; }
                    a["values"] = new JsonArray(Enumerable.Range(0, (int)n).Select(i => (JsonNode)JsonValue.Create(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan((int)(at + 4 * (ulong)i))))!).ToArray());
                    at += 4 * n;
                }
                else if (Layouts.TryGetValue(type, out var fields))
                {
                    if (d["Slot"] is { } slot) a["slot"] = slot.DeepClone();
                    if (d["RootParameterIndex"] is { } rp) a["rootParameterIndex"] = rp.DeepClone();
                    ulong size = (ulong)fields.Sum(f => f.EndsWith(":q", StringComparison.Ordinal) ? 8 : 4);
                    if (at + size > (ulong)bytes.Length) { a["error"] = "argument buffer ends before this argument"; args.Add(a); break; }
                    var values = new JsonObject();
                    foreach (var f in fields)
                    {
                        string fname = f.Split(':')[0];
                        if (f.EndsWith(":q", StringComparison.Ordinal)) { values[fname] = "0x" + BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan((int)at)).ToString("X16", CultureInfo.InvariantCulture); at += 8; }
                        else if (f.EndsWith(":i", StringComparison.Ordinal)) { values[fname] = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan((int)at)); at += 4; }
                        else { values[fname] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan((int)at)); at += 4; }
                    }
                    a["values"] = values;
                }
                else
                {
                    a["error"] = $"argument type '{type}' is not decoded by this wrapper (layout unknown here); later arguments of the command are not decoded";
                    args.Add(a);
                    break;
                }
                args.Add(a);
            }
            cmd["arguments"] = args;
            if (at - start > stride && stride != 0) cmd["warning"] = $"arguments span {at - start} bytes, more than the {stride}-byte stride";
            list.Add(cmd);
        }
        return list;
    }

    private static readonly Dictionary<string, string> WorkCalls = new(StringComparer.Ordinal)
    {
        ["DRAW"] = "DrawInstanced", ["DRAW_INDEXED"] = "DrawIndexedInstanced", ["DISPATCH"] = "Dispatch", ["DISPATCH_MESH"] = "DispatchMesh",
    };

    /// <summary>PIX expands an ExecuteIndirect into the calls of each executed command; its work items (children with a Global ID) are compared with the decoded work arguments.</summary>
    private static JsonObject CompareExpansion(List<GpuEvent> children, Dictionary<int, JsonObject> detail, List<JsonObject> commands, uint executed)
    {
        var work = children.Where(c => c.GlobalId != null).ToList();
        var items = new JsonArray();
        int mismatches = 0;
        for (int k = 0; k < work.Count; k++)
        {
            var w = work[k];
            var o = new JsonObject { ["command"] = k, ["index"] = w.Index, ["globalId"] = w.GlobalId, ["call"] = w.Name };
            var decoded = k < commands.Count ? commands[k]["arguments"]!.AsArray().Select(a => a!.AsObject())
                .FirstOrDefault(a => WorkCalls.ContainsKey(a["type"]!.GetValue<string>())) : null;
            if (decoded == null) { o["match"] = null; o["reason"] = "no decoded work argument for this command"; items.Add(o); continue; }
            var p = Params(detail.GetValueOrDefault(w.Index)?["apiCallData"]?.GetValue<string>());
            var diffs = new JsonArray();
            if (WorkCalls[decoded["type"]!.GetValue<string>()] != w.Name) diffs.Add($"call {w.Name} vs argument {decoded["type"]}");
            foreach (var (field, value) in decoded["values"]!.AsObject())
                if (Value(p, field) is { } pv && pv != value!.ToString()) diffs.Add($"{field}: PIX {pv} vs decoded {value}");
            o["match"] = diffs.Count == 0;
            if (diffs.Count > 0) { o["differences"] = diffs; mismatches++; }
            items.Add(o);
        }
        return new JsonObject
        {
            ["workItems"] = work.Count,
            ["executedByCount"] = executed,
            ["countMatches"] = work.Count == executed,
            ["mismatches"] = mismatches,
            ["items"] = items,
        };
    }
}
