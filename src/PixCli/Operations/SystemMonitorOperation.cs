using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Tools;

namespace PixCli.Operations;

/// <summary>
/// O1: PIX's System Monitor on this machine (PIX API connection document): device metrics
/// (machine and per-GPU info strings), the System Monitor counter catalog, and one sampling
/// attempt whose outcome is reported verbatim. No capture.
/// </summary>
internal sealed class SystemMonitorOperation : IOperation
{
    private static readonly string[] Sections = { "metrics", "catalog", "sampling" };

    public OperationSpec Spec { get; } = new(
        "system.monitor",
        "PIX System Monitor on this machine: device metrics (OS, CPU, memory, per-GPU driver/VRAM/feature level), the counter catalog (id, group, name, units, range, process type) and a sampling attempt. No capture.",
        "atom", "launchesProcesses", GpuApi.Source,
        new[]
        {
            new ParameterSpec("sections", "list", false, "Subset of metrics, catalog, sampling.", "all"),
            new ParameterSpec("name-contains", "string", false, "Catalog: case-insensitive substring of the counter display name."),
            new ParameterSpec("group-id", "int", false, "Catalog: only counters of this group."),
            new ParameterSpec("sample-ms", "int", false, "Sampling window.", "1000"),
            Page.CursorParameter,
            Page.LimitParameter,
            GpuPixtool.Timeout,
        },
        new[] { "O1" });

    public JsonNode Execute(OperationContext context)
    {
        GpuApi.Label(context);
        var sections = GpuPixtool.SplitList(context.Args.Get("sections")).ToList();
        if (sections.Count == 0 || sections.SequenceEqual(new[] { "all" })) sections = Sections.ToList();
        if (sections.FirstOrDefault(s => !Sections.Contains(s)) is { } bad)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"Unknown section '{bad}'; use {string.Join(", ", Sections)}.");
        string? contains = context.Args.Get("name-contains");
        uint? groupId = GpuShaderReferencesOperation.Optional(context, "group-id") is ulong g ? (uint)g : null;
        var page = Page.From(context);

        string runDir = context.Workspace.CreateRunDirectory(Spec.Name);
        context.Provenance["runDirectory"] = runDir;
        var res = new ApiHostRunner(context.AdmittedInstall, runDir).Run("system-monitor",
            new JsonObject { ["op"] = "connection.system-monitor", ["sampleMs"] = context.GetInt("sample-ms", 1000, 0, 60_000) },
            TimeSpan.FromSeconds(context.GetInt("timeout-seconds", 120, 5, 3600)));
        context.Provenance["apiHost"] = res.Invocation.DeepClone();
        var data = res.Data;

        var result = new JsonObject();
        if (sections.Contains("metrics")) result["metrics"] = data["metrics"]?.DeepClone();
        if (sections.Contains("catalog"))
        {
            var cat = data["counterCatalog"]!.AsObject();
            if (cat["error"] != null) result["catalog"] = cat.DeepClone();
            else
            {
                var counters = cat["counters"]!.AsArray().Select(c => c!.AsObject())
                    .Where(c => groupId == null || c["groupId"]!.GetValue<uint>() == groupId)
                    .Where(c => contains == null || c["displayName"]!.GetValue<string>().Contains(contains, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(c => c["id"]!.GetValue<uint>()).ToList();
                result["catalog"] = new JsonObject
                {
                    ["counterTotal"] = cat["counters"]!.AsArray().Count,
                    ["groups"] = cat["groups"]!.DeepClone(),
                    ["counters"] = page.Apply(counters, c => c.DeepClone(), "items"),
                };
            }
        }
        if (sections.Contains("sampling"))
        {
            var s = data["sampling"]!.DeepClone().AsObject();
            if (s["start"]?.GetValue<string>() is { } st && st != "ok")
            {
                s["state"] = st == PerfPermission.HResult
                    ? "blocked: StartCounterCollection returned 0x8ABC0076 = E_PIX_MISSING_PERFORMANCE_LOGGING_PERMISSIONS (PIX's own name for it; same as CollectTiming in gpu.timing)"
                    : "failed";
                if (st == PerfPermission.HResult) s["permissionEvidence"] = PerfPermission.Evidence();
            }
            else if (s["getCounterData"]?.GetValue<string>() is { } gd && gd.Contains("0x80004001", StringComparison.Ordinal))
            {
                // Observed with the permission granted (2026-11-21): Start/Stop succeed, GetCounterData is E_NOTIMPL.
                s["state"] = "unavailable: StartCounterCollection succeeded but GetCounterData returned E_NOTIMPL (0x80004001); PIX 2610.28 declares PIX_GET_COUNTER_DATA_DESC as a placeholder and ships no result interface, so sampled System Monitor values have no PIX API path. Sampled counters of a timing capture: timing.counters";
            }
            result["sampling"] = s;
        }
        return result;
    }
}
