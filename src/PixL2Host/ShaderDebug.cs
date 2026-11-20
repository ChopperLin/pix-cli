using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace PixL2Host;

/// <summary>
/// G4.3 / G4.4: PIX's capture shader debugger, driven through the engine opcodes the 2610.28 GUI
/// (GpuCaptureShaderDebugController / ShaderDebugEngineAdapter) sends:
/// PIX_OP_GET_DXBC_SHADER_TRACE creates the trace of one invocation and makes it the engine's
/// current debug session; GET_SHADER_DEBUG_CAN_STEP / STEP / RESET / GO move through it;
/// INSTRUCTION_OFFSET, SOURCE_LINE, SOURCE_FILE, VARIABLES and CALLSTACK read the current state.
/// Positions are "next instruction to execute"; variables are the state after the previous one.
/// </summary>
internal static class ShaderDebug
{
    private static readonly Dictionary<string, PixPipelineStageType> Stages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["vs"] = PixPipelineStageType.PIX_PIPELINE_STAGE_VS,
        ["ps"] = PixPipelineStageType.PIX_PIPELINE_STAGE_PS,
        ["cs"] = PixPipelineStageType.PIX_PIPELINE_STAGE_CS,
        ["gs"] = PixPipelineStageType.PIX_PIPELINE_STAGE_GS,
        ["hs"] = PixPipelineStageType.PIX_PIPELINE_STAGE_HS,
        ["ds"] = PixPipelineStageType.PIX_PIPELINE_STAGE_DS,
        ["ms"] = PixPipelineStageType.PIX_PIPELINE_STAGE_MS,
        ["as"] = PixPipelineStageType.PIX_PIPELINE_STAGE_AS,
        ["raygen"] = PixPipelineStageType.PIX_PIPELINE_STAGE_RAYGEN_SHADER_RECORD,
        ["node"] = PixPipelineStageType.PIX_PIPELINE_STAGE_DISPATCHGRAPH_NODE_SHADER,
    };

    private const int StepIn = 0, StepBackIn = 3; // Microsoft.PIX.StepType

    /// <summary>G4.3: one invocation stepped to completion (bounded), with per-step register writes.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Debug(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        var (gid, stage, stageName) = Target(request);
        var inv = Invocation(request["invocation"] as JsonObject ?? throw new HostException("host.usage", "request.invocation is required."));
        int maxSteps = request["maxSteps"]?.GetValue<int>() ?? 1024;
        string? artifactDir = request["artifactDir"]?.GetValue<string>();

        using var session = Session.Open(capture, timeout, ignore, lockMs);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var trace = GenerateTrace(session, gid, stage, inv, out var traceError);
        long traceMs = sw.ElapsedMilliseconds;
        if (trace == null)
            throw NoInvocation(traceError)
                ? new HostException("debug.no_invocation", $"PIX has no {stageName} invocation {InvText(inv)} at Global ID {gid} (E_PIX_SHADER_DEBUG_NO_INVOCATION_RECORDS).", traceError)
                : new HostException("debug.trace_failed", $"PIX could not trace {stageName} invocation {InvText(inv)} at Global ID {gid}.", traceError);

        sw.Restart();
        var start = Position(session);
        var prev = Leaves(Variables(session, preferHlsl: false));
        var steps = new JsonArray();
        bool completed = false;
        ulong executed = start.Offset;
        int line = start.Line;
        while (true)
        {
            if (!CanStep(session).Forward) { completed = true; break; }
            if (steps.Count >= maxSteps) break;
            Step(session, StepIn);
            var pos = Position(session);
            var now = Leaves(Variables(session, preferHlsl: false));
            steps.Add(new JsonObject
            {
                ["step"] = steps.Count,
                ["instructionOffset"] = executed,
                ["sourceLine"] = line <= 0 ? null : line,
                ["changed"] = Changed(prev, now),
            });
            prev = now;
            executed = pos.Offset;
            line = pos.Line;
        }
        long stepMs = sw.ElapsedMilliseconds;

        var end = Position(session);
        var result = new JsonObject
        {
            ["globalId"] = gid,
            ["stage"] = stageName,
            ["invocation"] = InvJson(stageName, inv),
            ["trace"] = trace.Describe(artifactDir),
            ["sourceLevel"] = trace.HasDebugInfo ? "available" : "missing_pdb",
            ["sourceFile"] = trace.HasDebugInfo ? TryNode(() => SourceFile(session)) : new JsonObject { ["state"] = "missing_pdb" },
            ["start"] = start.ToJson(),
            ["steps"] = new JsonObject { ["taken"] = steps.Count, ["completed"] = completed, ["maxSteps"] = maxSteps, ["items"] = steps },
            ["end"] = end.ToJson(),
            ["final"] = new JsonObject
            {
                ["il"] = LeafJson(Leaves(Variables(session, preferHlsl: false))),
                ["hlsl"] = trace.HasDebugInfo ? TryNode(() => LeafJson(Leaves(Variables(session, preferHlsl: true)))) : new JsonObject { ["state"] = "missing_pdb" },
                ["callstack"] = trace.HasDebugInfo ? TryNode(() => Callstack(session)) : new JsonObject { ["state"] = "missing_pdb" },
            },
            ["timings"] = new JsonObject { ["traceMs"] = traceMs, ["stepMs"] = stepMs },
            ["session"] = session.Steps.DeepClone(),
        };
        return result;
    }

    /// <summary>
    /// G4.4: for each invocation, PIX's "Run to NaN/Inf" (GET_SHADER_DEBUG_GO forward with toNanInf)
    /// from the start of its trace. Stopping before the end means PIX found a NaN/Inf result; one step
    /// back gives the state before that instruction, so the instruction and the values it produced are exact.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Exceptions(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        var (gid, stage, stageName) = Target(request);
        var invocations = (request["invocations"] as JsonArray ?? throw new HostException("host.usage", "request.invocations is required."))
            .Select(n => Invocation(n!.AsObject())).ToList();

        using var session = Session.Open(capture, timeout, ignore, lockMs);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var items = new JsonArray();
        int hits = 0, clean = 0, failed = 0, absent = 0, masks = 0;
        foreach (var inv in invocations)
        {
            var o = new JsonObject { ["invocation"] = InvJson(stageName, inv) };
            var trace = GenerateTrace(session, gid, stage, inv, out var traceError);
            if (trace == null)
            {
                bool none = NoInvocation(traceError);
                o["state"] = none ? "no_invocation" : "trace_failed";
                o["error"] = traceError;
                if (none) absent++; else failed++;
                items.Add(o);
                continue;
            }
            Send(session, PixOpcode.PIX_OP_GET_SHADER_DEBUG_RESET, null);
            Send(session, PixOpcode.PIX_OP_GET_SHADER_DEBUG_GO, new BlobBuilder().Append(1).Append(1).ToBlob());
            var stop = Position(session);
            var can = CanStep(session);
            if (!can.Forward)
            {
                o["state"] = "none";
                o["end"] = stop.ToJson();
                clean++;
                items.Add(o);
                continue;
            }
            hits++;
            o["state"] = "nan_or_inf";
            o["stoppedAt"] = stop.ToJson();
            var after = Leaves(Variables(session, preferHlsl: false));
            if (can.Back)
            {
                Step(session, StepBackIn);
                var instr = Position(session);
                var before = Leaves(Variables(session, preferHlsl: false));
                o["instruction"] = instr.ToJson();
                var changed = Changed(before, after);
                o["changed"] = changed;
                // DXBC registers are typeless: a comparison (ge / ine / ...) writes the all-ones mask 0xFFFFFFFF,
                // which PIX's Run to NaN/Inf flags as a NaN (DLSSRR-ON Dispatch 2823: 16 of 16 threads stopped at
                // `ge r4.xy` or `ine r0.w`). Flag such stops instead of presenting them as float NaNs.
                var flagged = changed.OfType<JsonObject>().Where(c => c["pixNanOrInf"]?.GetValue<bool>() == true).ToList();
                if (flagged.Count > 0 && flagged.All(c => string.Equals(c["value"]?.GetValue<string>(), "0xffffffff", StringComparison.OrdinalIgnoreCase)))
                {
                    o["hitKind"] = "all_ones_mask";
                    o["hitNote"] = "Every value PIX flagged is 0xFFFFFFFF, the result of a comparison on typeless (DXBC) registers; most likely not a float NaN. PIX stops at the first flagged result, so later real NaN/Inf in this invocation are not examined.";
                    masks++;
                }
                else if (flagged.Count > 0) o["hitKind"] = "float_nan_or_inf";
            }
            else
            {
                o["instruction"] = null;
                o["changed"] = null;
                o["note"] = "PIX reports no step back from the stop position; the producing instruction is unknown.";
            }
            items.Add(o);
        }
        return new JsonObject
        {
            ["globalId"] = gid,
            ["stage"] = stageName,
            ["counts"] = new JsonObject { ["invocations"] = invocations.Count, ["nanOrInf"] = hits, ["nanOrInfAllOnesMask"] = masks, ["none"] = clean, ["noInvocation"] = absent, ["traceFailed"] = failed },
            ["items"] = items,
            ["timings"] = new JsonObject { ["invocationsMs"] = sw.ElapsedMilliseconds },
            ["session"] = session.Steps.DeepClone(),
        };
    }

    /// <summary>
    /// G4.7: the debugger panes over one invocation's trace, as the GUI drives them: the invocation
    /// table (INVOCATION_COLUMN_NAMES / INVOCATION_DATA), breakpoints from source lines
    /// (OFFSETS_FROM_SOURCE_LOCATION → TOGGLE_BREAKPOINT) or instruction offsets, Run (GO forward)
    /// from stop to stop with the HLSL / IL variables and the Immediates expressions
    /// (GET_SHADER_DEBUG_IMMEDIATES) at each stop, then reverse stepping (STEP back) and Run back
    /// (GO backward) from the last stop. One trace, one sequence; nothing carries over between calls.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Debugger(string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        var (gid, stage, stageName) = Target(request);
        var inv = Invocation(request["invocation"] as JsonObject ?? throw new HostException("host.usage", "request.invocation is required."));
        var breakpoints = (request["breakpoints"] as JsonArray)?.Select(b => b!.AsObject()).ToList() ?? new List<JsonObject>();
        var expressions = (request["evaluate"] as JsonArray)?.Select(e => e!.GetValue<string>()).ToList() ?? new List<string>();
        int maxStops = request["maxStops"]?.GetValue<int>() ?? 16;
        int reverseSteps = request["reverseSteps"]?.GetValue<int>() ?? 0;
        bool runBack = request["runBack"]?.GetValue<bool>() ?? false;
        int maxVariables = request["maxVariables"]?.GetValue<int>() ?? 256;

        using var session = Session.Open(capture, timeout, ignore, lockMs);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var trace = GenerateTrace(session, gid, stage, inv, out var traceError);
        long traceMs = sw.ElapsedMilliseconds;
        if (trace == null)
            throw NoInvocation(traceError)
                ? new HostException("debug.no_invocation", $"PIX has no {stageName} invocation {InvText(inv)} at Global ID {gid} (E_PIX_SHADER_DEBUG_NO_INVOCATION_RECORDS).", traceError)
                : new HostException("debug.trace_failed", $"PIX could not trace {stageName} invocation {InvText(inv)} at Global ID {gid}.", traceError);
        sw.Restart();

        var start = Position(session);
        JsonObject? file = trace.HasDebugInfo ? TryNode(() => SourceFile(session)) as JsonObject : null;
        var result = new JsonObject
        {
            ["globalId"] = gid,
            ["stage"] = stageName,
            ["invocation"] = InvJson(stageName, inv),
            ["trace"] = trace.Describe(request["artifactDir"]?.GetValue<string>()),
            ["sourceLevel"] = trace.HasDebugInfo ? "available" : "missing_pdb",
            ["sourceFile"] = trace.HasDebugInfo ? file?.DeepClone() : new JsonObject { ["state"] = "missing_pdb" },
            ["invocationTable"] = InvocationTable(session),
            ["start"] = start.ToJson(),
        };

        // Breakpoints: each source line resolves to PIX's instruction offsets, every offset is set.
        var bpOut = new JsonArray();
        var set = new SortedSet<ulong>();
        foreach (var b in breakpoints)
        {
            var o = new JsonObject();
            var offsets = new List<ulong>();
            if (b["instructionOffset"] is JsonValue off)
            {
                o["instructionOffset"] = off.GetValue<ulong>();
                offsets.Add(off.GetValue<ulong>());
            }
            else
            {
                int line = b["line"]?.GetValue<int>() ?? throw new HostException("host.usage", "A breakpoint needs line or instructionOffset.");
                o["line"] = line;
                ulong fileId = b["fileId"]?.GetValue<ulong>() ?? (file?["id"]?.GetValue<ulong>() ?? 0);
                string path = b["file"]?.GetValue<string>() ?? file?["path"]?.GetValue<string>() ?? "";
                o["file"] = new JsonObject { ["id"] = fileId, ["path"] = path };
                if (!trace.HasDebugInfo)
                {
                    o["state"] = "missing_pdb";
                    bpOut.Add(o);
                    continue;
                }
                // The GUI passes its 0-based editor line with the source file's id and path, then retries with id 0
                // (GpuCaptureShaderDebugController.MapSourceLocationToInstructionOffsets).
                RawEngineRequest Map(ulong id) => session.TrySend(PixOpcode.PIX_OP_GET_SHADER_DEBUG_OFFSETS_FROM_SOURCE_LOCATION,
                    new BlobBuilder().Append(id).AppendUnicodeString(path).Append(line - 1).Append(0).ToBlob());
                var req = Map(fileId);
                if (req.Result.Failed && fileId != 0) req = Map(0);
                if (req.Result.Failed)
                {
                    o["state"] = "unresolved";
                    o["hresult"] = $"0x{req.Result.ErrorCode:X8}";
                    o["error"] = req.Result.ErrorCodeName;
                    bpOut.Add(o);
                    continue;
                }
                var p = new BlobParser(req.ResponseBlob ?? Array.Empty<byte>());
                int n = p.ParseStruct<int>();
                for (int i = 0; i < n; i++) offsets.Add(p.ParseStruct<ulong>());
                if (p.BytesRemaining != 0) throw new HostException("l2.unexpected_shape", $"Source location offsets have {p.BytesRemaining} unexplained bytes.");
            }
            var bound = new JsonArray();
            foreach (var x in offsets)
            {
                var r = session.TrySend(PixOpcode.PIX_OP_GET_SHADER_DEBUG_TOGGLE_BREAKPOINT,
                    new BlobBuilder().Append(1).Append(x).AppendAsciiString("").Append(0).ToBlob());
                var e = new JsonObject { ["instructionOffset"] = x, ["set"] = r.Result.Succeeded };
                if (r.Result.Failed)
                {
                    var q = new BlobParser(r.ResponseBlob ?? Array.Empty<byte>());
                    e["hresult"] = $"0x{r.Result.ErrorCode:X8}";
                    e["pixMessage"] = q.BytesRemaining > 0 && q.ParseAsciiString(out string m) ? m : null;
                }
                else set.Add(x);
                bound.Add(e);
            }
            o["state"] ??= offsets.Count == 0 ? "no_instructions" : "set";
            o["offsets"] = bound;
            bpOut.Add(o);
        }
        result["breakpoints"] = bpOut;

        // Run from stop to stop (GO forward stops at a breakpoint or the end of the trace).
        var stops = new JsonArray();
        var prev = Leaves(Variables(session, preferHlsl: false));
        bool reachedEnd = false;
        if (breakpoints.Count > 0)
        {
            while (stops.Count < maxStops)
            {
                if (!CanStep(session).Forward) { reachedEnd = true; break; }
                Send(session, PixOpcode.PIX_OP_GET_SHADER_DEBUG_GO, new BlobBuilder().Append(1).Append(0).ToBlob());
                var pos = Position(session);
                var can = CanStep(session);
                var now = Leaves(Variables(session, preferHlsl: false));
                stops.Add(new JsonObject
                {
                    ["stop"] = stops.Count,
                    ["position"] = pos.ToJson(),
                    ["atBreakpoint"] = set.Contains(pos.Offset),
                    ["atEnd"] = !can.Forward,
                    ["changedSincePrevious"] = BoundedArray(Changed(prev, now), maxVariables),
                    ["hlsl"] = trace.HasDebugInfo ? TryNode(() => Bounded(Leaves(Variables(session, preferHlsl: true)), maxVariables)) : new JsonObject { ["state"] = "missing_pdb" },
                    ["evaluate"] = Evaluate(session, expressions),
                });
                prev = now;
                if (!can.Forward) { reachedEnd = true; break; }
            }
        }
        result["run"] = new JsonObject { ["stops"] = stops, ["maxStops"] = maxStops, ["reachedEnd"] = reachedEnd, ["breakpointsSet"] = set.Count };
        if (breakpoints.Count == 0) result["evaluateAtStart"] = Evaluate(session, expressions);

        // Reverse stepping from where the run stopped (or the start when nothing ran).
        var back = new JsonArray();
        for (int i = 0; i < reverseSteps; i++)
        {
            if (!CanStep(session).Back) break;
            var after = Leaves(Variables(session, preferHlsl: false));
            Step(session, StepBackIn);
            var pos = Position(session);
            var before = Leaves(Variables(session, preferHlsl: false));
            back.Add(new JsonObject
            {
                ["step"] = i,
                ["position"] = pos.ToJson(),
                // Values the un-executed instruction had written (state after it → state before it).
                ["undone"] = Undone(before, after),
            });
        }
        JsonObject? runBackStop = null;
        if (runBack)
        {
            Send(session, PixOpcode.PIX_OP_GET_SHADER_DEBUG_GO, new BlobBuilder().Append(0).Append(0).ToBlob());
            var pos = Position(session);
            var can = CanStep(session);
            runBackStop = new JsonObject { ["position"] = pos.ToJson(), ["atBreakpoint"] = set.Contains(pos.Offset), ["atStart"] = !can.Back, ["evaluate"] = Evaluate(session, expressions) };
        }
        result["reverse"] = new JsonObject { ["requestedSteps"] = reverseSteps, ["steps"] = back, ["runBack"] = runBackStop };
        result["timings"] = new JsonObject { ["traceMs"] = traceMs, ["debuggerMs"] = sw.ElapsedMilliseconds };
        result["session"] = session.Steps.DeepClone();
        return result;
    }

    /// <summary>INVOCATION_COLUMN_NAMES (u32 n, then name + u32 isHex) and INVOCATION_DATA (u32 rows, u32 columns,
    /// per row u32 hasChildren + strings, optional i32 stage-name column).</summary>
    private static JsonObject InvocationTable(Session session)
    {
        var names = session.TrySend(PixOpcode.PIX_OP_GET_SHADER_DEBUG_INVOCATION_COLUMN_NAMES, null);
        if (names.Result.Failed) return new JsonObject { ["state"] = "failed", ["hresult"] = $"0x{names.Result.ErrorCode:X8}", ["error"] = names.Result.ErrorCodeName };
        var p = new BlobParser(names.ResponseBlob ?? Array.Empty<byte>());
        uint nc = p.ParseStruct<uint>();
        var cols = new JsonArray();
        for (int i = 0; i < nc; i++) cols.Add(new JsonObject { ["name"] = p.ParseUnicodeString(), ["isHex"] = p.ParseStruct<uint>() == 1 });
        if (p.BytesRemaining != 0) throw new HostException("l2.unexpected_shape", $"Invocation column names have {p.BytesRemaining} unexplained bytes.");
        var data = session.TrySend(PixOpcode.PIX_OP_GET_SHADER_DEBUG_INVOCATION_DATA, null);
        if (data.Result.Failed) return new JsonObject { ["state"] = "failed", ["columns"] = cols, ["hresult"] = $"0x{data.Result.ErrorCode:X8}", ["error"] = data.Result.ErrorCodeName };
        var q = new BlobParser(data.ResponseBlob ?? Array.Empty<byte>());
        uint rows = q.ParseStruct<uint>(), width = q.ParseStruct<uint>();
        if (rows > 1_000_000 || width > 1024) throw new HostException("l2.unexpected_shape", $"Invocation data claims {rows} rows of {width} columns.");
        var items = new JsonArray();
        for (int r = 0; r < rows; r++)
        {
            bool children = q.ParseStruct<uint>() == 1;
            var cells = new JsonArray();
            for (int c = 0; c < width; c++) cells.Add(q.ParseUnicodeString());
            items.Add(new JsonObject { ["hasChildren"] = children, ["cells"] = cells });
        }
        int? stageColumn = null;
        if (q.BytesRemaining >= 4) { int s = q.ParseStruct<int>(); stageColumn = s < 0 ? null : s; }
        if (q.BytesRemaining != 0) throw new HostException("l2.unexpected_shape", $"Invocation data has {q.BytesRemaining} unexplained bytes.");
        var count = session.TrySend(PixOpcode.PIX_OP_GET_SHADER_TRACE_INVOCATION_COUNT, null);
        int? invocations = count.Result.Succeeded && count.ResponseBlob?.Length >= 4 ? BitConverter.ToInt32(count.ResponseBlob, 0) : null;
        return new JsonObject { ["state"] = "ok", ["columns"] = cols, ["rows"] = items, ["stageNameColumn"] = stageColumn, ["traceInvocationCount"] = invocations };
    }

    /// <summary>The Immediates pane: PIX evaluates each expression at the current position (UTF-16 in, UTF-16 out).</summary>
    private static JsonArray Evaluate(Session session, List<string> expressions)
    {
        var arr = new JsonArray();
        foreach (var e in expressions)
        {
            var r = session.TrySend(PixOpcode.PIX_OP_GET_SHADER_DEBUG_IMMEDIATES, new BlobBuilder().AppendUnicodeString(e).ToBlob());
            var p = new BlobParser(r.ResponseBlob ?? Array.Empty<byte>());
            string text = p.BytesRemaining > 0 && p.ParseUnicodeString(out string s) ? s : null;
            // 2610.28 answers E_NOT_SUPPORTED for every expression on capture traces (DXBC and DXIL, fixture and game).
            var o = new JsonObject
            {
                ["expression"] = e,
                ["state"] = r.Result.Succeeded ? "ok" : r.Result.ErrorCode == unchecked((int)0x80070032) ? "unsupported" : "failed",
                ["text"] = text,
            };
            if (r.Result.Failed) { o["hresult"] = $"0x{r.Result.ErrorCode:X8}"; o["error"] = r.Result.ErrorCodeName; }
            arr.Add(o);
        }
        return arr;
    }

    private static JsonObject BoundedArray(JsonArray all, int max) => new()
    {
        ["total"] = all.Count,
        ["truncated"] = all.Count > max,
        ["items"] = new JsonArray(all.Take(max).Select(v => v!.DeepClone()).ToArray()),
    };

    private static JsonObject Bounded(Dictionary<string, Var> leaves, int max)
    {
        var all = LeafJson(leaves);
        var o = new JsonObject { ["total"] = all.Count, ["truncated"] = all.Count > max };
        o["items"] = new JsonArray(all.Take(max).Select(v => v!.DeepClone()).ToArray());
        return o;
    }

    /// <summary>Components whose value changes (or disappears) when one instruction is stepped back: what it had written.</summary>
    private static JsonArray Undone(Dictionary<string, Var> before, Dictionary<string, Var> after)
    {
        var arr = new JsonArray();
        foreach (var (name, v) in after.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (before.TryGetValue(name, out var b) && b.Value == v.Value) continue;
            var o = ValueJson(v);
            o["before"] = b == null ? null : b.Value;
            arr.Add(o);
        }
        return arr;
    }

    // ---- trace creation ----

    private sealed record Inv(uint A, uint B, uint C);

    private sealed class TraceData(byte[] trace, byte[] shader, byte[] debugInfo)
    {
        /// <summary>PIX returns an empty PDB part when the shader has no debug information.</summary>
        public bool HasDebugInfo => debugInfo.Length > 0;

        public JsonObject Describe(string? artifactDir)
        {
            var o = new JsonObject { ["ilType"] = IlType(shader) };
            foreach (var (name, ext, bytes) in new[] { ("trace", "pixst", trace), ("shader", "dxbc", shader), ("debugInfo", "pdb", debugInfo) })
            {
                var e = new JsonObject { ["bytes"] = bytes.Length, ["sha256"] = bytes.Length == 0 ? null : Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() };
                if (artifactDir != null && bytes.Length > 0)
                {
                    string path = Path.Combine(artifactDir, $"shader-trace.{ext}");
                    File.WriteAllBytes(path, bytes);
                    e["path"] = path;
                }
                o[name] = e;
            }
            return o;
        }
    }

    /// <summary>
    /// IL of the traced shader, from the parts of the container PIX returns (same container layout
    /// for both: "DXBC" magic, part count at byte 28, part offsets from byte 32, each part starting
    /// with its fourCC): a DXIL part means DXIL (SM 6.x), SHEX/SHDR mean DXBC (SM 5.x and older).
    /// </summary>
    internal static string IlType(byte[] container)
    {
        if (container.Length < 32 || container[0] != 'D' || container[1] != 'X' || container[2] != 'B' || container[3] != 'C') return "unknown";
        uint parts = BitConverter.ToUInt32(container, 28);
        var fourCcs = new List<string>();
        for (uint i = 0; i < parts && 32 + 4 * i + 4 <= container.Length; i++)
        {
            uint off = BitConverter.ToUInt32(container, (int)(32 + 4 * i));
            if (off + 4 <= container.Length) fourCcs.Add(System.Text.Encoding.ASCII.GetString(container, (int)off, 4));
        }
        return fourCcs.Contains("DXIL") ? "dxil" : fourCcs.Contains("SHEX") || fourCcs.Contains("SHDR") ? "dxbc" : "unknown";
    }

    /// <summary>E_PIX_SHADER_DEBUG_NO_INVOCATION_RECORDS: the coordinates name no invocation of this work item
    /// (pixel not covered, thread or vertex out of range).</summary>
    private static bool NoInvocation(JsonObject? error) => error?["hresult"]?.GetValue<string>() == "0x8ABC0048";

    private static (uint Gid, PixPipelineStageType Stage, string Name) Target(JsonObject request)
    {
        uint gid = request["globalId"]?.GetValue<uint>() ?? throw new HostException("host.usage", "request.globalId is required.");
        string stageName = (request["stage"]?.GetValue<string>() ?? throw new HostException("host.usage", "request.stage is required (" + string.Join(", ", Stages.Keys) + ").")).ToLowerInvariant();
        if (!Stages.TryGetValue(stageName, out var stage)) throw new HostException("host.usage", $"Unknown stage '{stageName}'; use one of " + string.Join(", ", Stages.Keys) + ".");
        return (gid, stage, stageName);
    }

    private static Inv Invocation(JsonObject o) => new(o["a"]?.GetValue<uint>() ?? 0, o["b"]?.GetValue<uint>() ?? 0, o["c"]?.GetValue<uint>() ?? 0);

    private static string InvText(Inv i) => $"({i.A}, {i.B}, {i.C})";

    private static JsonObject InvJson(string stage, Inv i) => stage switch
    {
        "vs" => new JsonObject { ["vertexId"] = i.A, ["instanceId"] = i.B },
        "ps" => new JsonObject { ["x"] = i.A, ["y"] = i.B, ["primitiveId"] = i.C },
        "gs" => new JsonObject { ["primitiveId"] = i.A, ["gsInstanceId"] = i.B },
        "hs" => new JsonObject { ["primitiveId"] = i.A, ["controlPointId"] = i.B },
        "ds" => new JsonObject { ["primitiveId"] = i.A },
        _ => new JsonObject { ["threadId"] = new JsonArray(i.A, i.B, i.C) },
    };

    /// <summary>
    /// GenerateShaderDxbcTraceRequest's blob: (GpuId &lt;&lt; 32 | stage), (a &lt;&lt; 32 | b), (c &lt;&lt; 32).
    /// VS a/b = vertex/instance id; PS a/b = x/y, c = primitive id; CS, MS, AS a/b/c = thread id;
    /// GS a/b = primitive id / GS instance; HS a/b = primitive id / control point; DS a = primitive id
    /// RayGen (launch index) and work-graph node: a/b/c = thread id; the blob has no node index, so
/// PIX traces the entry node (the GUI's MakeParam2/3 per stage; c is not sent for VS, GS, HS, DS).
    /// Response: three length-prefixed byte arrays (trace, DXBC container, PDB). Null when PIX refuses
    /// (its HRESULT and error text are returned in <paramref name="error"/>).
    /// </summary>
    private static TraceData? GenerateTrace(Session session, uint gid, PixPipelineStageType stage, Inv inv, out JsonObject? error)
    {
        error = null;
        var blob = new BlobBuilder()
            .Append(((ulong)gid << 32) | (uint)stage)
            .Append(((ulong)inv.A << 32) | inv.B)
            .Append((ulong)inv.C << 32)
            .ToBlob();
        var req = session.TrySend(PixOpcode.PIX_OP_GET_DXBC_SHADER_TRACE, blob);
        var p = new BlobParser(req.ResponseBlob ?? Array.Empty<byte>());
        if (req.Result.Failed)
        {
            string text = p.BytesRemaining > 0 && p.ParseUnicodeString(out string s) ? s : null;
            error = new JsonObject { ["hresult"] = $"0x{req.Result.ErrorCode:X8}", ["name"] = req.Result.ErrorCodeName, ["pixMessage"] = text };
            return null;
        }
        byte[] Part(string what)
        {
            if (!p.ParseStruct<uint>(out uint n)) throw new HostException("l2.unexpected_shape", $"Trace response has no {what} length.");
            var bytes = new byte[n];
            if (n > 0 && !p.ReadByteArray(bytes)) throw new HostException("l2.unexpected_shape", $"Trace response: {what} bytes did not parse.");
            return bytes;
        }
        var t = new TraceData(Part("trace"), Part("shader"), Part("debug info"));
        if (p.BytesRemaining != 0) throw new HostException("l2.unexpected_shape", $"Trace response has {p.BytesRemaining} unexplained bytes.");
        return t;
    }

    // ---- debugger state ----

    private sealed record Pos(ulong Offset, int Line)
    {
        /// <summary>PIX's source lines are 1-based; 0 means no source mapping (no PDB).</summary>
        public JsonObject ToJson() => new() { ["instructionOffset"] = Offset, ["sourceLine"] = Line <= 0 ? null : Line };
    }

    private static RawEngineRequest Send(Session session, PixOpcode op, byte[]? blob) => session.Send(op, blob);

    private static Pos Position(Session session)
    {
        var q = new BlobParser(Send(session, PixOpcode.PIX_OP_GET_SHADER_DEBUG_INSTRUCTION_OFFSET, null).ResponseBlob);
        ulong offset = q.ParseStruct<ulong>();
        var l = new BlobParser(Send(session, PixOpcode.PIX_OP_GET_SHADER_DEBUG_SOURCE_LINE, null).ResponseBlob);
        return new Pos(offset, l.ParseStruct<int>());
    }

    private static (bool Forward, bool Back) CanStep(Session session)
    {
        var p = new BlobParser(Send(session, PixOpcode.PIX_OP_GET_SHADER_DEBUG_CAN_STEP, null).ResponseBlob);
        return (p.ParseStruct<int>() != 0, p.ParseStruct<int>() != 0);
    }

    private static void Step(Session session, int stepType) =>
        Send(session, PixOpcode.PIX_OP_GET_SHADER_DEBUG_STEP, new BlobBuilder().Append(0).Append(stepType).ToBlob()); // 0 = IL-level step

    private static JsonObject SourceFile(Session session)
    {
        var q = new BlobParser(Send(session, PixOpcode.PIX_OP_GET_SHADER_DEBUG_SOURCE_FILE, null).ResponseBlob);
        return new JsonObject { ["id"] = q.ParseStruct<ulong>(), ["path"] = q.ParseUnicodeString() };
    }

    private static JsonArray Callstack(Session session)
    {
        var p = new BlobParser(Send(session, PixOpcode.PIX_OP_GET_SHADER_DEBUG_CALLSTACK, null).ResponseBlob);
        uint n = p.ParseStruct<uint>();
        var arr = new JsonArray();
        for (int i = 0; i < n; i++)
            arr.Add(new JsonObject { ["function"] = p.ParseUnicodeString(), ["sourceLine"] = p.ParseStruct<uint>(), ["instructionOffset"] = p.ParseStruct<ulong>(), ["sourceFileId"] = p.ParseStruct<ulong>() });
        return arr;
    }

    private sealed record Var(string Name, string Type, string Location, uint ChildCount, string Value, bool NanOrInf);

    /// <summary>ShaderDebugEngineAdapter.GetVariables: autos of the current lane, values as hex for IL registers.</summary>
    private static List<Var> Variables(Session session, bool preferHlsl)
    {
        var blob = new BlobBuilder().Append(preferHlsl ? 1 : 0).Append(1).AppendUnicodeString("hex").AppendUnicodeString("").Append(LaneFilter.ALL_LANES).Append(0u).ToBlob();
        var p = new BlobParser(Send(session, PixOpcode.PIX_OP_GET_SHADER_DEBUG_VARIABLES, blob).ResponseBlob);
        uint lanes = p.ParseStruct<uint>();
        if (lanes != 1) throw new HostException("l2.unexpected_shape", $"Expected one lane in a trace debug session, PIX reported {lanes}.");
        for (int i = 0; i < lanes; i++) { p.ParseStruct<uint>(); p.ParseStruct<uint>(); }
        uint nv = p.ParseStruct<uint>();
        var list = new List<Var>((int)nv);
        for (int j = 0; j < nv; j++)
        {
            p.ParseStruct<uint>(); // alive
            string name = p.ParseUnicodeString(), type = p.ParseUnicodeString(), location = p.ParseUnicodeString();
            uint children = p.ParseStruct<uint>();
            string value = p.ParseUnicodeString();
            bool nan = p.ParseStruct<uint>() != 0;
            list.Add(new Var(name, type, location, children, value, nan));
        }
        if (p.BytesRemaining != 0) throw new HostException("l2.unexpected_shape", $"Variables response has {p.BytesRemaining} unexplained bytes.");
        return list;
    }

    /// <summary>Leaf components with a value; PIX shows "&lt;unavailable&gt;" for components never written.</summary>
    private static Dictionary<string, Var> Leaves(List<Var> vars)
    {
        var d = new Dictionary<string, Var>(StringComparer.Ordinal);
        foreach (var v in vars)
            if (v.ChildCount == 0 && v.Value != "<unavailable>") d[v.Name] = v;
        return d;
    }

    /// <summary>Leaves whose value differs from (or is absent in) the previous state: the instruction's
    /// writes, plus inputs/constants PIX starts showing once they are referenced.</summary>
    private static JsonArray Changed(Dictionary<string, Var> before, Dictionary<string, Var> after)
    {
        var arr = new JsonArray();
        foreach (var (name, v) in after.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            if (!before.TryGetValue(name, out var b) || b.Value != v.Value)
                arr.Add(ValueJson(v));
        return arr;
    }

    private static JsonArray LeafJson(Dictionary<string, Var> leaves) =>
        new(leaves.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => (JsonNode)ValueJson(kv.Value)).ToArray());

    /// <summary>
    /// IL register values arrive as 32-bit hex for DXBC ("0x3f800000") and as "value (0xbits)" for
    /// DXIL SSA values ("1.00000000 (0x3f800000)"); both are also given as uint/int/float bit
    /// reinterpretations.
    /// </summary>
    private static JsonObject ValueJson(Var v)
    {
        var o = new JsonObject { ["name"] = v.Name, ["type"] = v.Type, ["value"] = v.Value, ["pixNanOrInf"] = v.NanOrInf };
        if (Bits(v.Value) is uint bits)
        {
            float f = BitConverter.UInt32BitsToSingle(bits);
            o["bits"] = new JsonObject
            {
                ["uint"] = bits,
                ["int"] = unchecked((int)bits),
                ["float"] = float.IsFinite(f) ? (double)f : null,
                ["floatClass"] = float.IsNaN(f) ? "nan" : float.IsInfinity(f) ? (f > 0 ? "+inf" : "-inf") : "finite",
            };
        }
        return o;
    }

    internal static uint? Bits(string value)
    {
        string? hex = null;
        if (value.StartsWith("0x", StringComparison.Ordinal)) hex = value[2..];
        else if (value.EndsWith(')') && value.LastIndexOf("(0x", StringComparison.Ordinal) is int at and >= 0) hex = value[(at + 3)..^1];
        return hex != null && hex.Length <= 8 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint b) ? b : null;
    }

    private static JsonNode? TryNode(Func<JsonNode?> f)
    {
        try { return f(); }
        catch (HostException ex) { return new JsonObject { ["error"] = ex.Code, ["message"] = ex.Message }; }
    }
}
