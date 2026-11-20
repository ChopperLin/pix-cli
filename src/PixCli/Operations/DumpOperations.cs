using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Tools;

namespace PixCli.Operations;

/// <summary>
/// One section of DxDmp's summary content map, classified (rule 9). DxDmp's list commands return
/// <c>{"items": [], "totalCount": 0}</c> both for an absent section and for an empty one; only the
/// summary's <c>content[]</c> entry ("availability", "present") tells them apart.
/// </summary>
public sealed record DumpSection(string Section, string? Command, string? Availability, bool? Present, string State, string Basis)
{
    public const string StatePresent = "present";
    public const string StateEmpty = "empty";
    public const string StateAbsent = "absent";
    public const string StateUnknown = "unknown";
    public const string StateParseFailed = "parse_failed";

    public bool HasData => State is StatePresent or StateEmpty;

    public JsonObject ToJson() => new()
    {
        ["section"] = Section,
        ["command"] = Command,
        ["availability"] = Availability,
        ["present"] = Present,
        ["state"] = State,
        ["basis"] = Basis,
    };

    /// <summary>Leading count of an availability text such as "12 resources", else null.</summary>
    public long? AvailabilityCount
    {
        get
        {
            if (Availability == null) return null;
            int i = 0;
            while (i < Availability.Length && char.IsDigit(Availability[i])) i++;
            return i > 0 && long.TryParse(Availability[..i], NumberStyles.None, CultureInfo.InvariantCulture, out long n) ? n : null;
        }
    }

    /// <param name="unfilteredCount">
    /// DxDmp's totalCount for the unfiltered section, or null when the call was filtered (an
    /// address / faulting filter) or is not a list. Only an unfiltered zero makes a present section "empty".
    /// </param>
    public static DumpSection Classify(JsonObject summary, string section, long? unfilteredCount)
    {
        var entry = (summary["content"] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(c => string.Equals(c["section"]?.GetValue<string>(), section, StringComparison.Ordinal));
        if (entry == null)
            return new DumpSection(section, null, null, null, StateUnknown, "section not listed in DxDmp's summary content map");
        string? availability = entry["availability"]?.GetValue<string>();
        bool? present = entry["present"]?.GetValue<bool>();
        string? command = entry["command"]?.GetValue<string>();
        const string map = "DxDmp summary content map";
        string state;
        string basis;
        if (string.Equals(availability, "absent", StringComparison.OrdinalIgnoreCase))
        {
            state = StateAbsent; basis = map + ": availability \"absent\" (not captured in this dump)";
        }
        else if (availability != null && availability.Replace("_", "-").Equals("parse-failed", StringComparison.OrdinalIgnoreCase))
        {
            state = StateParseFailed; basis = map + ": availability \"parse-failed\" (the driver blob was present but did not parse; see dump.summary driverBlob)";
        }
        else if (present == true)
        {
            state = unfilteredCount == 0 ? StateEmpty : StatePresent;
            basis = map + $": present, availability \"{availability}\"" + (unfilteredCount == 0 ? "; DxDmp listed 0 items" : "");
        }
        else if (unfilteredCount > 0)
        {
            state = StatePresent; basis = map + $": availability \"{availability}\", present false, but DxDmp listed {unfilteredCount} items";
        }
        else
        {
            state = StateUnknown; basis = map + $": availability \"{availability}\", present {(present is bool b ? b.ToString().ToLowerInvariant() : "not given")}; DxDmp's empty list does not prove the section is empty";
        }
        return new DumpSection(section, command, availability, present, state, basis);
    }
}

/// <summary>Shared plumbing for the D1-D10 DX dump atoms (source: DxDmp.exe, official PIX CLI).</summary>
internal static class DumpAtoms
{
    public static readonly ParameterSpec Dump = new("dump", "path", true, "DirectX dump (.dxdmp). Never modified; DxDmp reads a run-local copy.");
    public static readonly ParameterSpec Timeout = new("timeout-seconds", "int", false, "Bound for each DxDmp run (static read, no replay).", "120");

    // DxDmp section names from its summary content map (PIX 2610.28).
    public const string SectionDred = "DRED";
    public const string SectionPageFaults = "Page Faults";
    public const string SectionWaves = "Shader Waves";
    public const string SectionResources = "Resources";
    public const string SectionApiObjects = "API Objects";
    public const string SectionQueues = "Queues / Events";
    public const string SectionGpuState = "GPU State";
    public const string SectionGpuStatus = "GPU Status";
    public const string SectionBlobs = "Application Blobs";
    public const string SectionJournal = "D3D12 Journal";

    public sealed class Run : IDisposable
    {
        public required CaptureFile Dump { get; init; }
        public required string CopyPath { get; init; }
        public required string RunDirectory { get; init; }
        public required DxDmpRunner Tool { get; init; }
        public required JsonObject Provenance { get; init; }
        public required string PixBuild { get; init; }

        private JsonObject? summary;

        /// <summary>DxDmp summary (the router): every section atom gates on its content map.</summary>
        public JsonObject Summary => summary ??= Tool.Run("summary", CopyPath, "--full").AsObject();

        public JsonObject DumpKey => new()
        {
            ["sha256"] = Dump.Sha256,
            ["bytes"] = Dump.Bytes,
            ["pixBuild"] = PixBuild,
            ["dxdmpFileVersion"] = Tool.Identity["fileVersion"]?.DeepClone(),
        };

        public DumpSection Section(string name, long? unfilteredCount) => DumpSection.Classify(Summary, name, unfilteredCount);

        public string Artifact(string name) => Path.Combine(RunDirectory, name);

        /// <summary>Re-hashes the run-local copy (DxDmp must not change it), deletes it, then checks the caller's file.</summary>
        public void Dispose()
        {
            Provenance["dxdmpInvocations"] = Tool.Invocations.DeepClone();
            if (File.Exists(CopyPath))
            {
                string after;
                using (var s = File.OpenRead(CopyPath)) after = Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
                Provenance["dumpCopy"] = new JsonObject { ["path"] = CopyPath, ["unchangedAfterRun"] = after == Dump.Sha256 };
                try { File.Delete(CopyPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            Dump.VerifyUnchanged();
        }
    }

    public static Run Prepare(OperationContext context, string operation, string effects = "none (static read of a run-local copy; writes only run-directory logs)")
    {
        string path = context.Args.Get("dump") ?? throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--dump is required.",
            PixCliException.RecoveryAction("describe_operation", $"Run `pix-cli describe {operation}`."));
        var install = context.AdmittedInstall;
        var dump = CaptureFile.Identify(path, context.Workspace.Root);
        dump.RequireKind(CaptureKind.DxDump, operation);
        context.Provenance["dump"] = dump.ToKey();
        context.Provenance["sourceSupport"] = DxDmpRunner.SourceSupport;
        context.Provenance["effects"] = effects;

        string runDir = context.Workspace.CreateRunDirectory(operation);
        context.Provenance["runDirectory"] = runDir;
        var timeout = TimeSpan.FromSeconds(context.GetInt("timeout-seconds", 120, 5, 3600));
        var tool = DxDmpRunner.Create(install, runDir, timeout);
        context.Provenance["dxdmp"] = tool.Identity.DeepClone();
        string copy = dump.CopyToRunDirectory(runDir);
        return new Run
        {
            Dump = dump,
            CopyPath = copy,
            RunDirectory = runDir,
            Tool = tool,
            Provenance = context.Provenance,
            PixBuild = install.Admission!.BuildTag,
        };
    }

    /// <summary>
    /// A paged DxDmp list command, labelled with its section state. Absent / unknown / parse-failed
    /// sections carry no total or items (DxDmp's empty list is reported only as dxdmpReturned).
    /// </summary>
    public static JsonObject List(OperationContext context, Run run, string section, string command, IReadOnlyList<string> filterOptions,
                                  Func<JsonObject, long, JsonNode> project, string itemsName = "items", DumpSection? known = null)
    {
        var page = Page.From(context);
        var options = new List<string>(filterOptions)
        {
            "--offset", page.Offset.ToString(CultureInfo.InvariantCulture),
            "--limit", page.Limit.ToString(CultureInfo.InvariantCulture),
        };
        var json = run.Tool.Run(command, run.CopyPath, options.ToArray()).AsObject();
        var items = json["items"] as JsonArray ?? throw Shape(command, "items");
        long total = json["totalCount"]?.GetValue<long>() ?? throw Shape(command, "totalCount");
        bool filtered = filterOptions.Count > 0;
        var state = known ?? run.Section(section, filtered ? null : total);
        var result = new JsonObject
        {
            ["dumpKey"] = run.DumpKey,
            ["section"] = state.ToJson(),
            ["state"] = state.State,
        };
        if (!filtered && state.HasData && state.AvailabilityCount is long n && n != total)
            context.Warnings.Add(new JsonObject
            {
                ["code"] = "dump.count_mismatch",
                ["message"] = $"DxDmp's content map says \"{state.Availability}\" but {command} listed {total} items.",
            });
        if (state.State == DumpSection.StatePresent && !state.Present.GetValueOrDefault())
            context.Warnings.Add(new JsonObject { ["code"] = "dump.content_map_disagrees", ["message"] = state.Basis });

        if (!state.HasData)
        {
            result["total"] = null;
            result[itemsName] = null;
            result["dxdmpReturned"] = new JsonObject { ["totalCount"] = total, ["note"] = "DxDmp prints an empty list for absent and unknown sections too; not reported as empty." };
            return result;
        }
        int returned = items.Count;
        int next = page.Offset + returned;
        result["total"] = total;
        result["returned"] = returned;
        result["cursor"] = page.Offset.ToString(CultureInfo.InvariantCulture);
        result["nextCursor"] = next < total ? next.ToString(CultureInfo.InvariantCulture) : null;
        result["truncated"] = next < total;
        result[itemsName] = new JsonArray(items.Select((it, i) => project(it!.AsObject(), page.Offset + i)).ToArray());
        return result;
    }

    public static PixCliException Shape(string command, string field) =>
        new(ErrorCodes.DxDmpUnparseableOutput, $"DxDmp {command} JSON lacks '{field}'.");

    /// <summary>DxDmp prints "(unnamed)" for objects without a debug name; the PIX API returns null or "" for them.</summary>
    public static JsonNode? Name(JsonNode? name)
    {
        string? s = name?.GetValue<string>();
        return s is null or "" or "(unnamed)" ? null : s;
    }

    /// <summary>DxDmp prints "" for strings the dump does not hold (the PIX API returns a null pointer).</summary>
    public static JsonNode? NonEmpty(JsonNode? value) => value?.GetValue<string>() is { Length: > 0 } s ? s : null;

    public static JsonNode? Clone(JsonNode? node) => node?.DeepClone();

    /// <summary>A copy of a DxDmp object without the run-local file path (identity is dumpKey).</summary>
    public static JsonObject WithoutPath(JsonObject o)
    {
        var c = o.DeepClone().AsObject();
        c.Remove("filePath");
        return c;
    }
}

/// <summary>D1: crash verdict, error bucket, fidelity, driver-blob status and the classified content map.</summary>
internal sealed class DumpSummaryOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "dump.summary",
        "DX dump summary (DxDmp summary --full): crash type, error bucket, device error code, fidelity, driver blob status and every section's state (present / empty / absent / unknown / parse_failed).",
        "atom", "none", "dxdmp", new[] { DumpAtoms.Dump, DumpAtoms.Timeout }, new[] { "D1" });

    public JsonNode Execute(OperationContext context)
    {
        using var run = DumpAtoms.Prepare(context, Spec.Name);
        var s = run.Summary;
        if (s["fileSizeBytes"]?.GetValue<long>() is long size && size != run.Dump.Bytes)
            throw new PixCliException(ErrorCodes.Internal, $"DxDmp read {size} bytes but the dump has {run.Dump.Bytes}.");

        var sections = (s["content"] as JsonArray ?? throw DumpAtoms.Shape("summary", "content"))
            .OfType<JsonObject>()
            .Select(c => (JsonNode)DumpSection.Classify(s, c["section"]!.GetValue<string>(), null).ToJson())
            .ToArray();
        var waves = run.Section(DumpAtoms.SectionWaves, null);
        var queues = run.Section(DumpAtoms.SectionQueues, null);
        return new JsonObject
        {
            ["dumpKey"] = run.DumpKey,
            ["crash"] = new JsonObject
            {
                ["crashType"] = DumpAtoms.Clone(s["crashType"]),
                ["errorBucket"] = DumpAtoms.Clone(s["errorBucket"]),
                ["deviceErrorCode"] = DumpAtoms.Clone(s["deviceErrorCode"]),
                ["documentationLink"] = DumpAtoms.NonEmpty(s["documentationLink"]),
                ["briefDescription"] = DumpAtoms.NonEmpty(s["briefDescription"]),
                ["detailedDescription"] = DumpAtoms.NonEmpty(s["detailedDescription"]),
            },
            ["application"] = new JsonObject
            {
                ["applicationName"] = DumpAtoms.Clone(s["applicationName"]),
                ["executableName"] = DumpAtoms.Clone(s["executableName"]),
                ["applicationVersion"] = DumpAtoms.Clone(s["applicationVersion"]),
                ["engineName"] = DumpAtoms.Clone(s["engineName"]),
                ["engineVersion"] = DumpAtoms.Clone(s["engineVersion"]),
                ["applicationId"] = DumpAtoms.Clone(s["applicationId"]),
            },
            ["adapter"] = new JsonObject
            {
                ["description"] = DumpAtoms.Clone(s["gpuAdapter"]),
                ["vendor"] = DumpAtoms.Clone(s["gpuVendor"]),
                ["vendorId"] = DumpAtoms.Clone(s["vendorId"]),
                ["deviceId"] = DumpAtoms.Clone(s["deviceId"]),
                ["driverVersion"] = DumpAtoms.Clone(s["driverVersion"]),
            },
            ["file"] = new JsonObject
            {
                ["dumpGuid"] = DumpAtoms.Clone(s["dumpGuid"]),
                ["dumpVersion"] = DumpAtoms.Clone(s["dumpVersion"]),
                ["creationTimeUtc"] = DumpAtoms.Clone(s["creationTimeUtc"]),
                ["uploadedToWatson"] = DumpAtoms.Clone(s["uploadedToWatson"]),
                ["liveDebuggingDone"] = DumpAtoms.Clone(s["liveDebuggingDone"]),
            },
            ["fidelity"] = DumpAtoms.Clone(s["fidelity"]),
            ["driverBlob"] = DumpAtoms.Clone(s["driverBlob"]),
            // DxDmp prints waveCount 0 / faultingWaveCount 0 also when the waves section is absent.
            ["counts"] = new JsonObject
            {
                ["queues"] = new JsonObject { ["state"] = queues.State, ["value"] = queues.HasData ? DumpAtoms.Clone(s["queueCount"]) : null },
                ["waves"] = new JsonObject { ["state"] = waves.State, ["value"] = waves.HasData ? DumpAtoms.Clone(s["waveCount"]) : null },
                ["faultingWaves"] = new JsonObject { ["state"] = waves.State, ["value"] = waves.HasData ? DumpAtoms.Clone(s["faultingWaveCount"]) : null },
                ["basis"] = "a count is given only for a present section; DxDmp prints 0 for absent waves and null for unknown queues",
            },
            ["sections"] = new JsonArray(sections),
            ["next"] = "Query only sections whose state is present: dump.resources, dump.api-objects, dump.journal, dump.page-faults, dump.waves, dump.queues, dump.gpu-state, dump.blobs, dump.dred; dump.file-details for the environment.",
        };
    }
}

/// <summary>D1 / D2 / D3: DRED (runtime-provided breadcrumbs and page-fault data).</summary>
internal sealed class DumpDredOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "dump.dred",
        "DRED of a DX dump (DxDmp dred): device-removed extended data, auto-breadcrumbs and DRED page fault, or the section state when the dump holds none.",
        "atom", "none", "dxdmp", new[] { DumpAtoms.Dump, DumpAtoms.Timeout }, new[] { "D1", "D2", "D3" });

    public JsonNode Execute(OperationContext context)
    {
        using var run = DumpAtoms.Prepare(context, Spec.Name);
        var d = run.Tool.Run("dred", run.CopyPath).AsObject();
        bool available = d["available"]?.GetValue<bool>() ?? throw DumpAtoms.Shape("dred", "available");
        var section = run.Section(DumpAtoms.SectionDred, null);
        if (available && !section.HasData)
            context.Warnings.Add(new JsonObject { ["code"] = "dump.content_map_disagrees", ["message"] = "DxDmp dred reports available DRED but the content map says " + section.State });
        if (!available && section.HasData)
            context.Warnings.Add(new JsonObject { ["code"] = "dump.content_map_disagrees", ["message"] = "The content map lists DRED as present but DxDmp dred reports it unavailable." });
        bool has = available && section.HasData;
        return new JsonObject
        {
            ["dumpKey"] = run.DumpKey,
            ["section"] = section.ToJson(),
            ["state"] = has ? DumpSection.StatePresent : section.HasData ? DumpSection.StateUnknown : section.State,
            ["unavailableReason"] = available ? null : DumpAtoms.Clone(d["unavailableReason"]),
            ["autoBreadcrumbs"] = has ? DumpAtoms.Clone(d["autoBreadcrumbs"]) : null,
            ["pageFault"] = has ? DumpAtoms.Clone(d["pageFault"]) : null,
            ["dred"] = has ? DumpAtoms.WithoutPath(d) : null,
        };
    }
}

/// <summary>D1 / D2: GPU queues with their status and hardware statuses.</summary>
internal sealed class DumpQueuesOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "dump.queues",
        "GPU queues recorded in a DX dump and their status (DxDmp queues). Paged; absent / unknown sections are reported as such, never as an empty list.",
        "atom", "none", "dxdmp", new[] { DumpAtoms.Dump, Page.CursorParameter, Page.LimitParameter, DumpAtoms.Timeout }, new[] { "D1", "D2" });

    public JsonNode Execute(OperationContext context)
    {
        using var run = DumpAtoms.Prepare(context, Spec.Name);
        return DumpAtoms.List(context, run, DumpAtoms.SectionQueues, "queues", Array.Empty<string>(),
            (q, i) => { var c = q.DeepClone().AsObject(); c["queueIndex"] = i; return c; }, "queues");
    }
}

/// <summary>D2: events (driver events, D3D12 API events, markers) of one queue.</summary>
internal sealed class DumpEventsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "dump.events",
        "Events of one queue in a DX dump (DxDmp events --queue). Paged; the queue index is checked against dump.queues.",
        "atom", "none", "dxdmp",
        new[] { DumpAtoms.Dump, new ParameterSpec("queue", "int", false, "Queue index from dump.queues.", "0"), Page.CursorParameter, Page.LimitParameter, DumpAtoms.Timeout },
        new[] { "D2" });

    public JsonNode Execute(OperationContext context)
    {
        int queue = context.GetInt("queue", 0, 0, int.MaxValue);
        using var run = DumpAtoms.Prepare(context, Spec.Name);
        // DxDmp events answers an empty list for a queue index that does not exist: check first.
        var queues = run.Tool.Run("queues", run.CopyPath, "--full").AsObject();
        long queueCount = queues["totalCount"]?.GetValue<long>() ?? throw DumpAtoms.Shape("queues", "totalCount");
        var state = run.Section(DumpAtoms.SectionQueues, queueCount);
        if (state.State != DumpSection.StatePresent)
        {
            return new JsonObject
            {
                ["dumpKey"] = run.DumpKey,
                ["section"] = state.ToJson(),
                ["state"] = state.State,
                ["queue"] = queue,
                ["total"] = null,
                ["events"] = null,
                ["dxdmpReturned"] = new JsonObject { ["queueTotalCount"] = queueCount, ["note"] = "No queue is listed; events of queue " + queue + " are not reported as empty." },
            };
        }
        if (queue >= queueCount)
            throw new PixCliException(ErrorCodes.QueueNotFound, $"The dump lists {queueCount} queue(s); --queue {queue} is out of range.",
                PixCliException.RecoveryAction("list_queues", "Run dump.queues for the queue indices."));
        var result = DumpAtoms.List(context, run, DumpAtoms.SectionQueues, "events", new[] { "--queue", queue.ToString(CultureInfo.InvariantCulture) },
            (e, i) => { var c = e.DeepClone().AsObject(); c["listIndex"] = i; return c; }, "events", state);
        result["queue"] = queue;
        result["queueInfo"] = DumpAtoms.Clone((queues["items"] as JsonArray)?[queue]);
        return result;
    }
}

/// <summary>D3: document-level GPU page faults.</summary>
internal sealed class DumpPageFaultsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "dump.page-faults",
        "GPU page faults recorded in a DX dump (DxDmp page-faults): faulting VA, type, access, queue. Paged; absent is reported as absent. Resolve a VA with dump.resources --address.",
        "atom", "none", "dxdmp", new[] { DumpAtoms.Dump, Page.CursorParameter, Page.LimitParameter, DumpAtoms.Timeout }, new[] { "D3" });

    public JsonNode Execute(OperationContext context)
    {
        using var run = DumpAtoms.Prepare(context, Spec.Name);
        return DumpAtoms.List(context, run, DumpAtoms.SectionPageFaults, "page-faults", Array.Empty<string>(),
            (f, i) => { var c = f.DeepClone().AsObject(); c["listIndex"] = i; return c; }, "pageFaults");
    }
}

/// <summary>D4: shader waves (stage, status, exceptions, shader hash).</summary>
internal sealed class DumpWavesOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "dump.waves",
        "Shader waves in a DX dump (DxDmp waves): stage, status, exceptions, shader hash. --filter faulting keeps faulting waves. Paged; absent is reported as absent.",
        "atom", "none", "dxdmp",
        new[] { DumpAtoms.Dump, new ParameterSpec("filter", "string", false, "all or faulting.", "all"), Page.CursorParameter, Page.LimitParameter, DumpAtoms.Timeout },
        new[] { "D4" });

    public JsonNode Execute(OperationContext context)
    {
        string filter = context.Args.Get("filter") ?? "all";
        if (filter is not ("all" or "faulting"))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--filter must be all or faulting, got '{filter}'.");
        using var run = DumpAtoms.Prepare(context, Spec.Name);
        var opts = filter == "faulting" ? new[] { "--filter", "faulting" } : Array.Empty<string>();
        var result = DumpAtoms.List(context, run, DumpAtoms.SectionWaves, "waves", opts,
            (w, i) => { var c = w.DeepClone().AsObject(); c["listIndex"] = i; return c; }, "waves");
        result["filter"] = filter;
        return result;
    }
}

/// <summary>D5: shader code of one wave (ISA without files; IL / HLSL with the caller's .cso / .pdb) and its suspected fault locations.</summary>
internal sealed class DumpShaderOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "dump.shader",
        "Shader code of one wave in a DX dump (DxDmp shader) plus suspected fault locations (DxDmp shader-fault-locations). ISA needs no files; IL needs --shader-object, HLSL also --pdb.",
        "atom", "none", "dxdmp",
        new[]
        {
            DumpAtoms.Dump,
            new ParameterSpec("wave", "int", true, "Wave index from dump.waves."),
            new ParameterSpec("type", "string", false, "ISA, IL or HLSL.", "ISA"),
            new ParameterSpec("shader-object", "path", false, "Compiled shader object (.cso/.dxil) matching the wave's shader hash; copied to the run directory."),
            new ParameterSpec("pdb", "path", false, "Shader PDB matching the wave's shader hash (with --shader-object, for HLSL); copied to the run directory."),
            new ParameterSpec("start-line", "int", false, "First source line (1-based)."),
            new ParameterSpec("end-line", "int", false, "Last source line (1-based, inclusive)."),
            DumpAtoms.Timeout,
        },
        new[] { "D5" });

    public JsonNode Execute(OperationContext context)
    {
        int wave = context.GetInt("wave", -1, 0, int.MaxValue);
        if (wave < 0) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "--wave is required.");
        string type = (context.Args.Get("type") ?? "ISA").ToUpperInvariant();
        if (type is not ("ISA" or "IL" or "HLSL")) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--type must be ISA, IL or HLSL, got '{type}'.");
        using var run = DumpAtoms.Prepare(context, Spec.Name);
        var waves = run.Tool.Run("waves", run.CopyPath, "--full").AsObject();
        long waveCount = waves["totalCount"]?.GetValue<long>() ?? throw DumpAtoms.Shape("waves", "totalCount");
        var section = run.Section(DumpAtoms.SectionWaves, waveCount);
        var result = new JsonObject
        {
            ["dumpKey"] = run.DumpKey,
            ["section"] = section.ToJson(),
            ["state"] = section.State,
            ["wave"] = wave,
            ["type"] = type,
        };
        if (section.State != DumpSection.StatePresent)
        {
            result["shader"] = null;
            result["faultLocations"] = null;
            return result;
        }
        if (wave >= waveCount)
            throw new PixCliException(ErrorCodes.DumpWaveNotFound, $"The dump lists {waveCount} wave(s); --wave {wave} is out of range.",
                PixCliException.RecoveryAction("list_waves", "Run dump.waves for the wave indices."));
        result["waveInfo"] = DumpAtoms.Clone((waves["items"] as JsonArray)?[wave]);

        var opts = new List<string> { "--wave", wave.ToString(CultureInfo.InvariantCulture), "--type", type };
        foreach (var (arg, flag) in new[] { ("shader-object", "--shader-object"), ("pdb", "--pdb") })
        {
            if (context.Args.Get(arg) is not { } p) continue;
            string full = Path.GetFullPath(p);
            if (!File.Exists(full)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--{arg} does not exist: {full}");
            string copy = run.Artifact(arg + Path.GetExtension(full));
            File.Copy(full, copy);
            opts.Add(flag);
            opts.Add(copy);
        }
        foreach (var (arg, flag) in new[] { ("start-line", "--start-line"), ("end-line", "--end-line") })
            if (context.Args.Get(arg) != null) { opts.Add(flag); opts.Add(context.GetInt(arg, 1, 1, int.MaxValue).ToString(CultureInfo.InvariantCulture)); }

        var (shader, shaderText) = run.Tool.RunAllowText("shader", run.CopyPath, opts.ToArray());
        result["shader"] = shader?.DeepClone() ?? new JsonObject { ["state"] = "unavailable", ["dxdmpMessage"] = shaderText };
        var (faults, faultText) = run.Tool.RunAllowText("shader-fault-locations", run.CopyPath, "--wave", wave.ToString(CultureInfo.InvariantCulture));
        result["faultLocations"] = faults?.DeepClone() ?? new JsonObject { ["state"] = "unavailable", ["dxdmpMessage"] = faultText };
        return result;
    }
}

/// <summary>D6: resources (name, GPU VA range, dimension, format, state), optionally those covering one address.</summary>
internal sealed class DumpResourcesOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "dump.resources",
        "Resources recorded in a DX dump (DxDmp resources): name, GPU VA, size, dimension, format, state. --address keeps resources covering one GPU VA. Paged.",
        "atom", "none", "dxdmp",
        new[] { DumpAtoms.Dump, new ParameterSpec("address", "string", false, "GPU virtual address (hex 0x..., e.g. a page-fault VA)."), Page.CursorParameter, Page.LimitParameter, DumpAtoms.Timeout },
        new[] { "D6" });

    public JsonNode Execute(OperationContext context)
    {
        string? address = context.Args.Get("address");
        if (address != null && !(address.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && ulong.TryParse(address[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _)))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--address must be hex like 0x1A000, got '{address}'.");
        using var run = DumpAtoms.Prepare(context, Spec.Name);
        var opts = address != null ? new[] { "--address", address } : Array.Empty<string>();
        var result = DumpAtoms.List(context, run, DumpAtoms.SectionResources, "resources", opts, (r, i) => Resource(r, i, address != null), "resources");
        result["address"] = address;
        if (address != null)
            result["isFaultingResourceBasis"] = "With --address, DxDmp sets isFaultingResource for every resource covering the queried address (observed: true for the match, false in the unfiltered list of the same dump); it is not evidence of a fault.";
        result["identity"] = "DxDmp lists no API object id for a resource: a resource is (dumpKey, listIndex in DxDmp order, name). The list index is only stable for unfiltered pages.";
        return result;
    }

    internal static JsonObject Resource(JsonObject r, long index, bool addressQuery)
    {
        ulong va = r["address"]?.GetValue<ulong>() ?? 0;
        ulong size = r["sizeBytes"]?.GetValue<ulong>() ?? 0;
        var o = new JsonObject
        {
            [addressQuery ? "matchIndex" : "listIndex"] = index,
            ["name"] = DumpAtoms.Name(r["name"]),
            ["nameAsShown"] = DumpAtoms.Clone(r["name"]),
            ["gpuVirtualAddress"] = va == 0 && size == 0 ? null : JsonValue.Create(va),
            ["gpuVirtualAddressHex"] = va == 0 && size == 0 ? null : $"0x{va:X}",
            ["sizeBytes"] = va == 0 && size == 0 ? null : JsonValue.Create(size),
            ["addressRange"] = va == 0 && size == 0 ? "absent" : "present",
            ["dimension"] = DumpAtoms.Clone(r["dimension"]),
            ["format"] = DumpAtoms.Clone(r["format"]),
            ["state"] = DumpAtoms.NonEmpty(r["state"]),
            ["isFaultingResource"] = DumpAtoms.Clone(r["isFaultingResource"]),
        };
        return o;
    }
}

/// <summary>D7: live D3D12 API objects.</summary>
internal sealed class DumpApiObjectsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "dump.api-objects",
        "Live D3D12 API objects recorded in a DX dump (DxDmp api-objects): id, name, type. Paged.",
        "atom", "none", "dxdmp", new[] { DumpAtoms.Dump, Page.CursorParameter, Page.LimitParameter, DumpAtoms.Timeout }, new[] { "D7" });

    public JsonNode Execute(OperationContext context)
    {
        using var run = DumpAtoms.Prepare(context, Spec.Name);
        return DumpAtoms.List(context, run, DumpAtoms.SectionApiObjects, "api-objects", Array.Empty<string>(), (a, i) => new JsonObject
        {
            ["apiObjectId"] = DumpAtoms.Clone(a["id"]),
            ["name"] = DumpAtoms.Name(a["name"]),
            ["nameAsShown"] = DumpAtoms.Clone(a["name"]),
            ["type"] = DumpAtoms.Clone(a["type"]),
        }, "objects");
    }
}

/// <summary>D8 (+ GPU Status of D1): driver GPU state tables and per-block GPU status.</summary>
internal sealed class DumpGpuStateOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "dump.gpu-state",
        "Driver GPU state register tables (DxDmp gpu-state, paged by table) and per-GPU-block status text (DxDmp gpu-status) of a DX dump, each with its section state.",
        "atom", "none", "dxdmp", new[] { DumpAtoms.Dump, Page.CursorParameter, Page.LimitParameter, DumpAtoms.Timeout }, new[] { "D8", "D1" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        using var run = DumpAtoms.Prepare(context, Spec.Name);
        var state = run.Tool.Run("gpu-state", run.CopyPath).AsObject();
        var status = run.Tool.Run("gpu-status", run.CopyPath).AsObject();
        var stateSection = run.Section(DumpAtoms.SectionGpuState, null);
        var statusSection = run.Section(DumpAtoms.SectionGpuStatus, null);

        bool stateAvailable = state["available"]?.GetValue<bool>() ?? throw DumpAtoms.Shape("gpu-state", "available");
        var tables = state["tables"] as JsonArray ?? new JsonArray();
        var stateResult = new JsonObject { ["section"] = stateSection.ToJson() };
        if (stateAvailable && stateSection.HasData)
        {
            var paged = page.Apply(tables.Select(t => t!.AsObject()).ToList(), t => t.DeepClone(), "tables");
            foreach (var kv in paged.ToList()) stateResult[kv.Key] = kv.Value?.DeepClone();
            stateResult["state"] = tables.Count == 0 ? DumpSection.StateEmpty : DumpSection.StatePresent;
        }
        else
        {
            stateResult["state"] = stateSection.HasData ? DumpSection.StateUnknown : stateSection.State;
            stateResult["unavailableReason"] = DumpAtoms.Clone(state["unavailableReason"]);
            stateResult["total"] = null;
            stateResult["tables"] = null;
        }

        bool statusAvailable = status["available"]?.GetValue<bool>() ?? throw DumpAtoms.Shape("gpu-status", "available");
        var statusResult = new JsonObject { ["section"] = statusSection.ToJson() };
        if (statusAvailable && statusSection.HasData)
        {
            statusResult["state"] = DumpSection.StatePresent;
            statusResult["text"] = DumpAtoms.Clone(status["text"]);
        }
        else
        {
            statusResult["state"] = statusSection.HasData ? DumpSection.StateUnknown : statusSection.State;
            statusResult["unavailableReason"] = DumpAtoms.Clone(status["unavailableReason"]);
            statusResult["text"] = null;
        }
        return new JsonObject { ["dumpKey"] = run.DumpKey, ["gpuState"] = stateResult, ["gpuStatus"] = statusResult };
    }
}

/// <summary>D9: file metadata, application, device and driver configuration, feature caps, adapter, OS, CPU, memory.</summary>
internal sealed class DumpFileDetailsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "dump.file-details",
        "File details of a DX dump: file metadata, application, device configuration (flags decoded), driver dump configuration, feature caps / driver tier, adapter, OS, CPU, memory (9 DxDmp commands).",
        "atom", "none", "dxdmp", new[] { DumpAtoms.Dump, DumpAtoms.Timeout }, new[] { "D9" });

    /// <summary>D3D12_DEVICE_FLAGS (Windows SDK 10.0.26100 d3d12.h).</summary>
    private static readonly (uint Bit, string Name)[] DeviceFlags =
    {
        (0x1, "D3D12_DEVICE_FLAG_DEBUG_LAYER_ENABLED"),
        (0x2, "D3D12_DEVICE_FLAG_GPU_BASED_VALIDATION_ENABLED"),
        (0x4, "D3D12_DEVICE_FLAG_SYNCHRONIZED_COMMAND_QUEUE_VALIDATION_DISABLED"),
        (0x8, "D3D12_DEVICE_FLAG_DRED_AUTO_BREADCRUMBS_ENABLED"),
        (0x10, "D3D12_DEVICE_FLAG_DRED_PAGE_FAULT_REPORTING_ENABLED"),
        (0x20, "D3D12_DEVICE_FLAG_DRED_WATSON_REPORTING_ENABLED"),
        (0x40, "D3D12_DEVICE_FLAG_DRED_BREADCRUMB_CONTEXT_ENABLED"),
        (0x80, "D3D12_DEVICE_FLAG_DRED_USE_MARKERS_ONLY_BREADCRUMBS"),
        (0x100, "D3D12_DEVICE_FLAG_SHADER_INSTRUMENTATION_ENABLED"),
        (0x200, "D3D12_DEVICE_FLAG_AUTO_DEBUG_NAME_ENABLED"),
        (0x400, "D3D12_DEVICE_FLAG_FORCE_LEGACY_STATE_VALIDATION"),
    };

    public JsonNode Execute(OperationContext context)
    {
        using var run = DumpAtoms.Prepare(context, Spec.Name);
        JsonObject R(string command) => run.Tool.Run(command, run.CopyPath).AsObject();
        var file = DumpAtoms.WithoutPath(R("file-metadata"));
        if (file["fileSizeBytes"]?.GetValue<long>() is long size && size != run.Dump.Bytes)
            throw new PixCliException(ErrorCodes.Internal, $"DxDmp read {size} bytes but the dump has {run.Dump.Bytes}.");
        var device = R("device-config");
        var deviceOut = device.DeepClone().AsObject();
        deviceOut["flagsDecoded"] = DecodeFlags(device["flags"]);
        return new JsonObject
        {
            ["dumpKey"] = run.DumpKey,
            ["file"] = file,
            ["application"] = R("application"),
            ["deviceConfig"] = deviceOut,
            ["driverConfig"] = R("driver-config"),
            ["featureCaps"] = R("feature-caps"),
            ["adapter"] = R("adapter"),
            ["os"] = R("os-info"),
            ["cpu"] = R("cpu-info"),
            ["memory"] = R("memory"),
        };
    }

    /// <summary>DxDmp prints D3D12_DEVICE_CONFIGURATION_DESC.Flags as a decimal string.</summary>
    internal static JsonObject DecodeFlags(JsonNode? flags)
    {
        string? raw = flags?.ToString();
        if (raw == null || !uint.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out uint v))
            return new JsonObject { ["state"] = "unknown", ["raw"] = raw };
        uint known = DeviceFlags.Aggregate(0u, (a, f) => a | f.Bit);
        return new JsonObject
        {
            ["state"] = "present",
            ["hex"] = $"0x{v:X8}",
            ["names"] = new JsonArray(DeviceFlags.Where(f => (v & f.Bit) != 0).Select(f => (JsonNode)JsonValue.Create(f.Name)!).ToArray()),
            ["unnamedBits"] = (v & ~known) == 0 ? null : $"0x{v & ~known:X8}",
            ["basis"] = "D3D12_DEVICE_FLAGS names from Windows SDK 10.0.26100 d3d12.h; bits it does not name are reported raw",
        };
    }
}

/// <summary>D1: the D3D12 runtime journal (last-N error events) of the summary document.</summary>
internal sealed class DumpJournalOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "dump.journal",
        "D3D12 runtime journal of a DX dump (DxDmp journal): last-N runtime error events with severity, code, message, thread, tick count. Paged.",
        "atom", "none", "dxdmp", new[] { DumpAtoms.Dump, Page.CursorParameter, Page.LimitParameter, DumpAtoms.Timeout }, new[] { "D1" });

    public JsonNode Execute(OperationContext context)
    {
        using var run = DumpAtoms.Prepare(context, Spec.Name);
        return DumpAtoms.List(context, run, DumpAtoms.SectionJournal, "journal", Array.Empty<string>(),
            (e, i) => { var c = e.DeepClone().AsObject(); c["listIndex"] = i; return c; }, "entries");
    }
}

/// <summary>D10: application blobs; --out-dir extracts their raw bytes (effectful).</summary>
internal sealed class DumpBlobsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "dump.blobs",
        "Application blobs of a DX dump (DxDmp blobs): tag and metadata, paged. --out-dir extracts every blob's raw bytes (effectful; PIX does not decode them).",
        "atom", "writesLocalArtifacts", "dxdmp",
        new[]
        {
            DumpAtoms.Dump,
            new ParameterSpec("out-dir", "path", false, "Extract every blob here (DxDmp blobs --out-dir). Must not exist or be empty; nothing is written when the section is absent."),
            Page.CursorParameter, Page.LimitParameter, DumpAtoms.Timeout,
        },
        new[] { "D10" });

    public JsonNode Execute(OperationContext context)
    {
        string? outDir = context.Args.Get("out-dir") is { } o ? Path.GetFullPath(o) : null;
        if (outDir != null && Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any())
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--out-dir is not empty: {outDir}",
                PixCliException.RecoveryAction("choose_new_out", "Pass a directory that does not exist yet or is empty."));
        if (outDir != null && File.Exists(outDir))
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, $"--out-dir is a file: {outDir}");
        using var run = DumpAtoms.Prepare(context, Spec.Name, outDir == null
            ? "none (static read of a run-local copy; writes only run-directory logs)"
            : "extracts blob files into --out-dir (only when the section has blobs); static read of a run-local copy");
        var result = DumpAtoms.List(context, run, DumpAtoms.SectionBlobs, "blobs", Array.Empty<string>(),
            (b, i) => { var c = b.DeepClone().AsObject(); c["listIndex"] = i; return c; }, "blobs");
        if (outDir == null) return result;

        var state = result["state"]!.GetValue<string>();
        if (state != DumpSection.StatePresent)
        {
            result["extraction"] = new JsonObject { ["state"] = state, ["outDir"] = outDir, ["written"] = 0, ["note"] = "Nothing extracted; --out-dir was not created." };
            return result;
        }
        string staging = run.Artifact("blobs");
        run.Tool.Run("blobs", run.CopyPath, "--out-dir", staging);
        Directory.CreateDirectory(outDir);
        var files = new JsonArray();
        foreach (var f in Directory.EnumerateFiles(staging).OrderBy(f => f, StringComparer.Ordinal))
        {
            string dest = Path.Combine(outDir, Path.GetFileName(f));
            File.Copy(f, dest);
            string sha;
            using (var s = File.OpenRead(dest)) sha = Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
            files.Add(new JsonObject { ["path"] = dest, ["bytes"] = new FileInfo(dest).Length, ["sha256"] = sha });
        }
        result["extraction"] = new JsonObject { ["state"] = files.Count > 0 ? "written" : "empty", ["outDir"] = outDir, ["written"] = files.Count, ["files"] = files };
        return result;
    }
}
