using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using PixCli.Contracts;
using PixCli.Host;

namespace PixCli.Operations;

public static class OperationCatalog
{
    public static readonly IReadOnlyList<IOperation> All = new IOperation[]
    {
        new CapabilitiesOperation(),
        new DescribeOperation(),
        new DoctorOperation(),
        new VersionOperation(),
        new CaptureInfoOperation(),
        new CaptureUpgradeOperation(),
        new GpuInfoOperation(),
        new GpuEventsOperation(),
        new GpuEventOperation(),
        new GpuStateOperation(),
        new GpuReplayCheckOperation(),
        new GpuTimingOperation(),
        new GpuResourceOperation(),
        new GpuResourceBatchOperation(),
        new GpuResourceHistoryOperation(),
        new GpuCountersOperation(),
        new GpuPixelHistoryOperation(),
        new GpuShaderReferencesOperation(),
        new GpuPsoUsageOperation(),
        new GpuWarningsOperation(),
        new GpuMeshOperation(),
        new GpuShaderOutputOperation(),
        new AcquireProcessesOperation(),
        new AcquireGpuCaptureOperation(),
        new AcquireLaunchCaptureOperation(),
        new SystemMonitorOperation(),
        new GpuShaderOperation(),
        new GpuResourcesOperation(),
        new GpuObjectsOperation(),
        new GpuScreenshotOperation(),
        new GpuExportTargetOperation(),
        new GpuDebugLayerOperation(),
        new GpuRecaptureOperation(),
        new GpuExportCppOperation(),
        new GpuReplayCpuTimingOperation(),
        new GpuShaderDebugOperation(),
        new GpuShaderExceptionsOperation(),
        new GpuShaderStatsOperation(),
        new GpuObjectInventoryOperation(),
        new GpuDescriptorHeapsOperation(),
        new GpuHeapsOperation(),
        new TimingInfoOperation(),
        new TimingEventsOperation(),
        new TimingExecutionsOperation(),
        new TimingCountersOperation(),
        new TimingContextSwitchesOperation(),
        new TimingSamplesOperation(),
        new TimingSampleTreeOperation(),
        new TimingFileIoOperation(),
        new TimingMemoryOperation(),
        new TimingPageFaultsOperation(),
        new TimingGpuResidencyOperation(),
        new TimingDirectStorageOperation(),
        new TimingHealthOperation(),
        new TimingInventoryOperation(),
        new TimingMarkersOperation(),
        new TimingGpuWorkOperation(),
        new TimingCpuGpuLinksOperation(),
        new TimingCustomDataOperation(),
        new TimingApiObjectsOperation(),
        new TimingResolveSymbolsOperation(),
        new TimingCaptureOperation(),
        new TimingRangeOperation(),
        new TimingMetricsOperation(),
        new TimingCompareOperation(),
        new TimingEventStacksOperation(),
        new TimingAllocationsOperation(),
        new TimingCallTreeOperation(),
        new TimingFunctionOperation(),
        new TimingWaitsOperation(),
        new TimingCpuUsageOperation(),
        new TimingEventPivotOperation(),
        new TimingHotPathOperation(),
        new TimingNormalizationOperation(),
        new TimingMetricSeriesOperation(),
        new TimingBookmarksOperation(),
        new TimingChecklistOperation(),
        new TimingExtractRangeOperation(),
        new GpuOccupancyOperation(),
        new GpuHighFrequencyCountersOperation(),
        new GpuDrPixOperation(),
        new GpuCounterValuesOperation(),
        new GpuAccelerationStructureOperation(),
        new GpuShaderTablesOperation(),
        new GpuDxrInvocationsOperation(),
        new GpuWorkGraphOperation(),
        new GpuBindingsOperation(),
        new GpuRootConstantsOperation(),
        new GpuD3DStateOperation(),
        new AcquireD3DSettingsOperation(),
        new GpuPowerStatesOperation(),
        new GpuScreenshotPlanesOperation(),
        new GpuRootSignatureHlslOperation(),
        new GpuWorkGraphInputsOperation(),
        new GpuExportDdsOperation(),
        new GpuShaderAnalysisOperation(),
        new GpuResourceStatesOperation(),
        new GpuShaderSymbolsOperation(),
        new GpuTextureStatsOperation(),
        new GpuTextureRenderOperation(),
        new GpuTextureCompareOperation(),
        new GpuMarkerWorkOperation(),
        new GpuCpuTimelineOperation(),
        new GpuShaderDisassemblyOperation(),
        new GpuShaderDebuggerOperation(),
        new GpuBufferFormatOperation(),
        new GpuAccessedResourcesOperation(),
        new GpuFenceEdgesOperation(),
        new GpuIndirectArgsOperation(),
        new GpuBufferCompareOperation(),
        new GpuMatchOperation(),
        new GpuPixelHistoryBatchOperation(),
        new GpuPixelTraceOperation(),
        new GpuFrameOutlineOperation(),
        new GpuFrameOverviewOperation(),
        new GpuShaderIndexOperation(),
        new GpuShaderAccessOperation(),
        new GpuResourceHistoryOperation(edges: true),
        new GpuExportTargetsOperation(),
        new GpuFrameReportOperation(),
        new GpuShaderDebugBatchOperation(),
        new GpuOrientationOperation(),
        new DumpSummaryOperation(),
        new DumpDredOperation(),
        new DumpQueuesOperation(),
        new DumpEventsOperation(),
        new DumpPageFaultsOperation(),
        new DumpWavesOperation(),
        new DumpShaderOperation(),
        new DumpResourcesOperation(),
        new DumpApiObjectsOperation(),
        new DumpGpuStateOperation(),
        new DumpFileDetailsOperation(),
        new DumpJournalOperation(),
        new DumpBlobsOperation(),
    };

    public static IOperation? Find(string name) =>
        All.FirstOrDefault(o => string.Equals(o.Spec.Name, name, StringComparison.Ordinal));

    public static PixCliException Unknown(string name) =>
        new(ErrorCodes.UsageUnknownOperation, $"Unknown operation '{name}'.",
            PixCliException.RecoveryAction("list_operations", "Run `pix-cli capabilities` for the operation directory."),
            new JsonObject { ["known"] = new JsonArray(All.Select(o => (JsonNode)JsonValue.Create(o.Spec.Name)!).ToArray()) });
}

internal sealed class CapabilitiesOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "capabilities", "Operation directory. --detail adds every parameter contract.",
        "meta", "none", "cli", Array.Empty<ParameterSpec>(), Array.Empty<string>());

    public JsonNode Execute(OperationContext context) => new JsonObject
    {
        ["operations"] = new JsonArray(OperationCatalog.All.Select(o => (JsonNode)o.Spec.ToJson(context.Detail)).ToArray()),
        ["total"] = OperationCatalog.All.Count,
        ["next"] = "Run `pix-cli describe <operation>` for one operation's full contract.",
    };
}

internal sealed class DescribeOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "describe", "Complete parameter contract of one operation: `describe <operation>`.",
        "meta", "none", "cli", Array.Empty<ParameterSpec>(), Array.Empty<string>());

    public JsonNode Execute(OperationContext context)
    {
        string? name = context.Args.Positionals.FirstOrDefault();
        if (name == null)
        {
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "describe needs an operation name.",
                PixCliException.RecoveryAction("list_operations", "Run `pix-cli capabilities` for names."));
        }
        var op = OperationCatalog.Find(name) ?? throw OperationCatalog.Unknown(name);
        return op.Spec.ToJson(detail: true);
    }
}

internal sealed class VersionOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "version", "CLI build, schema, content fingerprint and admitted PIX builds.",
        "meta", "none", "cli", Array.Empty<ParameterSpec>(), Array.Empty<string>());

    public JsonNode Execute(OperationContext context)
    {
        var asm = typeof(VersionOperation).Assembly;
        string location = asm.Location;
        string? fingerprint = File.Exists(location) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(location))).ToLowerInvariant() : null;
        return new JsonObject
        {
            ["cliVersion"] = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? asm.GetName().Version?.ToString(),
            ["schema"] = Envelope.Schema,
            ["assemblySha256"] = fingerprint,
            ["runtime"] = Environment.Version.ToString(),
            ["admittedHosts"] = new JsonArray(AdmittedHosts.All.Select(h => (JsonNode)new JsonObject
            {
                ["installVersion"] = h.InstallVersion,
                ["fileVersion"] = h.FileVersion,
                ["buildTag"] = h.BuildTag,
                ["profile"] = h.Profile,
            }).ToArray()),
        };
    }
}
