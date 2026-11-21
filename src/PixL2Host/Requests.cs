using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace PixL2Host;

/// <summary>Request dispatch. Holds no PIX types itself: they are JIT-bound only inside the handlers.</summary>
internal static class Requests
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JsonObject Execute(JsonObject request)
    {
        string op = request["op"]?.GetValue<string>() ?? throw new HostException("host.usage", "request.op is required.");
        string capture = request["capture"]?.GetValue<string>() ?? throw new HostException("host.usage", "request.capture is required.");
        if (!Path.IsPathFullyQualified(capture)) throw new HostException("host.usage", "request.capture must be an absolute path.");
        if (!File.Exists(capture)) throw new HostException("capture.not_found", $"No file at {capture}.");
        var timeout = TimeSpan.FromMilliseconds(request["stepTimeoutMs"]?.GetValue<int>() ?? 300_000);
        bool ignore = request["ignoreIncompatibilities"]?.GetValue<bool>() ?? false;
        int lockMs = request["analysisLockTimeoutMs"]?.GetValue<int>() ?? 15 * 60 * 1000;
        SessionOptions.Apply(request);

        if (op == "gpu.l2-batch") return Batch.Run(capture, request, timeout, ignore, lockMs);
        return Dispatch(op, capture, request, timeout, ignore, lockMs);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static JsonObject Dispatch(string op, string capture, JsonObject request, TimeSpan timeout, bool ignore, int lockMs)
    {
        return op switch
        {
            "gpu.pixel-history" => PixelHistory.Run(capture, request, timeout, ignore, lockMs),
            "gpu.pixel-trace" => PixelTrace.Run(capture, request, timeout, ignore, lockMs),
            "gpu.shader-references" => ShaderReferences.Run(capture, request, timeout, ignore, lockMs),
            "gpu.warnings" => Warnings.Run(capture, request, timeout, ignore, lockMs),
            "gpu.pso-usage" => PsoUsage.Run(capture, request, timeout, ignore, lockMs),
            "gpu.mesh-input" => Geometry.MeshInput(capture, request, timeout, ignore, lockMs),
            "gpu.mesh" => Geometry.Mesh(capture, request, timeout, ignore, lockMs),
            "gpu.shader-output" => Geometry.ShaderOutput(capture, request, timeout, ignore, lockMs),
            "gpu.shader-debug" => ShaderDebug.Debug(capture, request, timeout, ignore, lockMs),
            "gpu.shader-exceptions" => ShaderDebug.Exceptions(capture, request, timeout, ignore, lockMs),
            "gpu.shader-debugger" => ShaderDebug.Debugger(capture, request, timeout, ignore, lockMs),
            "gpu.api-object-inventory" => ApiObjectInventory.Run(capture, request, timeout, ignore, lockMs),
            "gpu.descriptor-heaps" => DescriptorHeaps.Run(capture, request, timeout, ignore, lockMs),
            "gpu.acceleration-structure" => AccelerationStructure.Run(capture, request, timeout, ignore, lockMs),
            "gpu.dxr-invocations" => DxrInvocations.Run(capture, request, timeout, ignore, lockMs),
            "gpu.work-graph-nodes" => WorkGraphNodes.Run(capture, request, timeout, ignore, lockMs),
            "gpu.bindings" => Bindings.Run(capture, request, timeout, ignore, lockMs),
            "gpu.root-constants" => RootConstants.Run(capture, request, timeout, ignore, lockMs),
            "gpu.d3d-state" => D3DState.Run(capture, request, timeout, ignore, lockMs),
            "gpu.resource-states" => ResourceStates.Run(capture, request, timeout, ignore, lockMs),
            "gpu.shader-symbols" => ShaderSymbols.Run(capture, request, timeout, ignore, lockMs),
            "gpu.cpu-timeline" => CpuTimeline.Run(capture, request, timeout, ignore, lockMs),
            "gpu.shader-disassembly" => ShaderCode.Run(capture, request, timeout, ignore, lockMs),
            "gpu.buffer-format" => BufferFormat.Run(capture, request, timeout, ignore, lockMs),
            "timing.checklist" => TimingStorage.Checklist(capture),
            "timing.extract-range" => TimingStorage.Extract(capture, request),
            "gpu.root-signature-hlsl" => RootSignatureHlsl.Run(capture, request, timeout, ignore, lockMs),
            "gpu.work-graph-inputs" => WorkGraphInputs.Run(capture, request, timeout, ignore, lockMs),
            _ => throw new HostException("host.usage", $"Unknown request op '{op}'."),
        };
    }
}

/// <summary>Kept apart from <see cref="Session"/> so Requests itself binds no PIX types.</summary>
internal static class SessionOptions
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Apply(JsonObject request)
    {
        Session.CleanTeardown = request["cleanTeardown"]?.GetValue<bool>() ?? false;
        Session.AdapterId = request["adapterId"]?.GetValue<ulong>();
    }
}
