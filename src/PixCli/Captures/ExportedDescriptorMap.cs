using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PixCli.Contracts;

namespace PixCli.Captures;

/// <summary>Read selected CBV/SRV/UAV slots from the documented pixtool C++ export.
/// The generated C++ grammar is unsupported and pinned to 2610.28. Never execute the export.</summary>
internal static class ExportedDescriptorMap
{
    internal record Result(ulong? HeapId, Dictionary<uint, JsonObject> Slots, string? Reason);
    private static Result Unknown(string reason) => new(null, new(), reason);
    private static readonly Regex Function = new(@"^void (\w+)\(\)");
    private static readonly Regex Populate = new(@"^PopulateCommandList_(\d+)_(\d+)_(\d+)$");
    private static readonly Regex HeapId = new(@"g_descriptorHeap_(\d+)\.Get\(\)");
    private static readonly Regex AnyHeapRef = new(@"g_descriptorHeap_(\d+)\b");
    private static readonly Regex HeapType = new(@"D3D12_DESCRIPTOR_HEAP_DESC heapDesc = \{ D3D12_DESCRIPTOR_HEAP_TYPE_(\w+),");
    private static readonly Regex HeapCreation = new(@"IID_PPV_ARGS\(&g_descriptorHeap_(\d+)\)");
    private static readonly Regex InitOrderCall = new(@"^\s*CreateAppResources_(\d+)\(\);");
    private static readonly Regex FrameFunction = new(@"^void (RenderFrame_\d+)\(\)");
    private static readonly Regex WorkerCall = new(@"^\s*(RenderFrame_\d+)\(\);");
    private static readonly Regex HelperCall = new(@"^\s*((?:ModifyDescriptors|CreateDescriptors|PopulateCommandList)_\w+)\(\);");
    private static readonly Regex ResourceArgument = new(@"^\s*Create(?:ShaderResourceView|UnorderedAccessView)_\w+\(GetResource\((\d+)\)\.Get\(\),");
    private static readonly Regex BatchDeclaration = new(@"^\s*ID3D12CommandList\* commandLists\[(\d+)\];$");
    private static readonly Regex BatchEntry = new(@"^\s*commandLists\[(\d+)\] = (?:GetCommandList\((\d+)\)|g_utilityCommandList)\.Get\(\);$");
    private static readonly Regex ExecuteBatch = new(@"->ExecuteCommandLists\((_countof\(commandLists\)|\d+), commandLists\);$");

    /// <summary>Validate a gpu.export-cpp receipt against the capture and build before launching expensive hosts.</summary>
    internal static string? ValidateReceipt(string receipt, CaptureFile capture, string build)
    {
        if (!File.Exists(receipt)) throw new PixCliException(ErrorCodes.UsageInvalidArgument, "C++ export receipt not found.");
        JsonNode? root;
        try { root = JsonNode.Parse(File.ReadAllText(receipt)); }
        catch (JsonException) { throw new PixCliException(ErrorCodes.UsageInvalidArgument, "C++ export receipt is not valid JSON."); }
        if (root?["schema"]?.ToString() != "pix-cli/0.1" || root["ok"]?.GetValue<bool>() != true || root["operation"]?.ToString() != "gpu.export-cpp"
            || root["provenance"]?["pix"]?["buildTag"]?.ToString() != "WinPIX_release_2610.28001" || build != "WinPIX_release_2610.28001"
            || root["data"]?["input"]?["sha256"]?.ToString() != capture.Sha256 || root["data"]?["input"]?["bytes"]?.GetValue<long>() != capture.Bytes)
            throw new PixCliException(ErrorCodes.UsageInvalidArgument, "C++ receipt must identify this capture, the admitted build and a successful gpu.export-cpp.");
        return root["data"]?["outputDirectory"]?.GetValue<string>();
    }

    public static Result Read(string receipt, CaptureFile capture, string build, uint commandGid, string command, HashSet<uint> slots)
    {
        string? dir = ValidateReceipt(receipt, capture, build);
        if (dir == null || !Directory.Exists(dir)) return Unknown("Export directory unavailable.");
        var initFiles = ResolveInitFiles(dir);
        var workers = Directory.GetFiles(dir, "RenderFrameWorker_*.cpp").Order(StringComparer.Ordinal).ToArray();
        string renderFramePath = Path.Combine(dir, "RenderFrame.cpp");
        if (initFiles == null || workers.Length == 0 || !File.Exists(renderFramePath))
            return Unknown("Unsupported resource initialization or worker layout.");

        // Follow command-list recording parts in order. Reset and ClearState invalidate inherited heaps.
        string? target = null, recording = null, current = null;
        string[] bound = Array.Empty<string>();
        string[]? atEvent = null;
        string[] pendingHeaps = Array.Empty<string>();
        int lastPart = -1;
        bool nextCall = false;
        var gidComment = new Regex(@"^\s*// GlobalId\s*=\s*" + commandGid.ToString(CultureInfo.InvariantCulture) + @"\s*$");
        foreach (string file in Directory.GetFiles(dir, "CommandLists_*.cpp").Order(StringComparer.Ordinal))
        foreach (string line in File.ReadLines(file))
        {
            if (Function.Match(line) is { Success: true } f)
            {
                pendingHeaps = Array.Empty<string>();
                current = f.Groups[1].Value;
                var part = Populate.Match(current);
                if (!part.Success) { recording = null; bound = Array.Empty<string>(); continue; }
                var key = part.Groups[1].Value + "_" + part.Groups[2].Value;
                int n = int.Parse(part.Groups[3].Value, CultureInfo.InvariantCulture);
                if (key != recording || n != lastPart + 1) bound = Array.Empty<string>();
                recording = key;
                lastPart = n;
            }
            if (line.Contains("->Reset(") || line.Contains("->ClearState(")) bound = Array.Empty<string>();
            if (line.Contains("->SetDescriptorHeaps("))
                bound = line.Contains("_countof(ppHeaps), ppHeaps") ? pendingHeaps : Array.Empty<string>();
            if (line.Contains("ID3D12DescriptorHeap* ppHeaps[]"))
                pendingHeaps = HeapId.Matches(line).Select(m => m.Groups[1].Value).ToArray();
            if (nextCall && line.Contains("->"))
            {
                nextCall = false;
                if (target != null || current == null || !line.Contains("->" + command + "(", StringComparison.Ordinal))
                    return Unknown("Export command does not uniquely match the PIX event.");
                target = current;
                atEvent = bound;
            }
            if (line.Contains("// GlobalId")) nextCall = gidComment.IsMatch(line);
        }
        if (target == null || atEvent == null || !Populate.Match(target).Success) return Unknown("No matching command list in the export.");

        var initCalls = new List<string>();
        var resourceHeaps = new HashSet<string>();
        string? type = null;
        foreach (string initFile in initFiles)
        foreach (string line in File.ReadLines(initFile))
        {
            if (HeapType.Match(line) is { Success: true } kind) type = kind.Groups[1].Value;
            if (HeapCreation.Match(line) is { Success: true } create)
            {
                if (type == "CBV_SRV_UAV") resourceHeaps.Add(create.Groups[1].Value);
                type = null;
            }
            if (HelperCall.Match(line) is { Success: true } fn) initCalls.Add(fn.Groups[1].Value);
        }
        var candidates = atEvent.Where(resourceHeaps.Contains).Distinct().ToList();
        if (candidates.Count != 1) return Unknown("Resource descriptor heap at the command is unresolved.");
        string heap = candidates[0];
        string token = "GetCpuDescriptor(g_descriptorHeap_" + heap + ".Get(), ";

        // Fail closed on inline descriptor copies or direct writes to our heap inside initialization files.
        foreach (string initFile in initFiles)
        foreach (string line in File.ReadLines(initFile))
        {
            if (line.Contains(token, StringComparison.Ordinal)) return Unknown("Inline descriptor write during initialization.");
            if (line.Contains("CopyDescriptors", StringComparison.Ordinal)) return Unknown("Descriptor copy requires a separate mapping.");
        }

        var writes = new Dictionary<string, Dictionary<uint, JsonObject>>(StringComparer.Ordinal);
        var copyHelpers = new HashSet<string>(StringComparer.Ordinal);
        foreach (string file in Directory.GetFiles(dir, "Descriptors_*.cpp").Concat(Directory.GetFiles(dir, "ModifyDescriptors_*.cpp")))
        {
            string? helperName = null;
            Dictionary<uint, JsonObject>? changes = null;
            bool helperHasCopy = false;
            var helperHeaps = new HashSet<string>(StringComparer.Ordinal);
            void FinalizeHelper()
            {
                if (helperName != null && helperHasCopy && (helperHeaps.Count == 0 || helperHeaps.Contains(heap)))
                    copyHelpers.Add(helperName);
            }
            int lineNo = 0;
            foreach (string line in File.ReadLines(file))
            {
                lineNo++;
                if (line.StartsWith("void ", StringComparison.Ordinal))
                {
                    FinalizeHelper();
                    var f = Function.Match(line);
                    if (!f.Success || !writes.TryAdd(f.Groups[1].Value, changes = new())) return Unknown("Unsupported descriptor helper.");
                    helperName = f.Groups[1].Value;
                    helperHasCopy = false;
                    helperHeaps.Clear();
                }
                if (line.Contains("g_descriptorHeap_", StringComparison.Ordinal))
                    foreach (Match m in AnyHeapRef.Matches(line)) helperHeaps.Add(m.Groups[1].Value);
                if (line.Contains("CopyDescriptors", StringComparison.Ordinal))
                {
                    if (helperName == null) return Unknown("Descriptor copy requires a separate mapping.");
                    helperHasCopy = true;
                }
                int pos = line.IndexOf(token, StringComparison.Ordinal);
                if (pos < 0) continue;
                var tail = line.AsSpan(pos + token.Length);
                int close = tail.IndexOf(')');
                if (close < 0 || !uint.TryParse(tail[..close], out uint slot) || changes == null) return Unknown("Dynamic descriptor destination.");
                if (!slots.Contains(slot)) continue;
                var resource = ResourceArgument.Match(line);
                changes[slot] = new JsonObject { ["apiObjectId"] = resource.Success ? ulong.Parse(resource.Groups[1].Value, CultureInfo.InvariantCulture) : null,
                    ["file"] = Path.GetFileName(file), ["line"] = lineNo };
            }
            FinalizeHelper();
        }

        var currentSlots = new Dictionary<uint, JsonObject>();
        string? Apply(string helper)
        {
            if (copyHelpers.Contains(helper)) return "Descriptor copy requires a separate mapping.";
            if (!writes.TryGetValue(helper, out var updates)) return "Missing descriptor helper.";
            foreach (var (slot, change) in updates) currentSlots[slot] = change;
            return null;
        }
        var targetPart = Populate.Match(target);
        string listId = targetPart.Groups[1].Value, recordingId = targetPart.Groups[2].Value;
        foreach (var call in initCalls)
        {
            if (call.StartsWith("CreateDescriptors_", StringComparison.Ordinal) || call.StartsWith("ModifyDescriptors_", StringComparison.Ordinal))
            {
                if (Apply(call) is string err) return Unknown(err);
            }
            else if (Populate.Match(call) is { Success: true } initPart && initPart.Groups[1].Value == listId)
            {
                return Unknown("Command list was populated during resource initialization.");
            }
        }

        var expected = new List<string>();
        foreach (string line in File.ReadLines(renderFramePath))
        {
            if (WorkerCall.Match(line) is { Success: true } wc)
            {
                expected.Add(wc.Groups[1].Value);
                continue;
            }
            if (HelperCall.Match(line).Success || line.Contains("->ExecuteCommandLists(", StringComparison.Ordinal)
                || line.Contains("CopyDescriptors", StringComparison.Ordinal) || line.Contains(token, StringComparison.Ordinal))
                return Unknown("Unsupported frame dispatch layout in RenderFrame.cpp.");
        }
        if (expected.Count == 0 || expected.Distinct(StringComparer.Ordinal).Count() != expected.Count)
            return Unknown("Unverified frame worker call order.");

        var workerBodies = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (string workerFile in workers)
        {
            List<string>? body = null;
            foreach (string line in File.ReadLines(workerFile))
            {
                if (FrameFunction.Match(line) is { Success: true } ff)
                {
                    if (!workerBodies.TryAdd(ff.Groups[1].Value, body = new List<string>()))
                        return Unknown("Duplicate frame worker definition.");
                    continue;
                }
                body?.Add(line);
            }
        }
        if (!expected.All(workerBodies.ContainsKey)) return Unknown("Unverified frame worker call order.");

        bool targetRecorded = false;
        var entries = new Dictionary<int, string>();
        int batchSize = 0;
        Dictionary<uint, JsonObject>? snapshot = null;
        foreach (string fnName in expected)
        {
            batchSize = 0;
            entries.Clear();
            foreach (string line in workerBodies[fnName])
            {
                if (line.Contains(token, StringComparison.Ordinal)) return Unknown("Inline descriptor write during frame playback.");
                if (line.Contains("CopyDescriptors", StringComparison.Ordinal)) return Unknown("Descriptor copy requires a separate mapping.");
                if (HelperCall.Match(line) is { Success: true } fn)
                {
                    string call = fn.Groups[1].Value;
                    var part = Populate.Match(call);
                    if (part.Success && part.Groups[1].Value == listId)
                    {
                        if (part.Groups[2].Value != recordingId || part.Groups[3].Value == "0") targetRecorded = false;
                        if (call == target) targetRecorded = true;
                    }
                    if (call.StartsWith("ModifyDescriptors_", StringComparison.Ordinal) || call.StartsWith("CreateDescriptors_", StringComparison.Ordinal))
                    {
                        if (Apply(call) is string err) return Unknown(err);
                    }
                }
                if (BatchDeclaration.Match(line) is { Success: true } declaration)
                {
                    batchSize = int.Parse(declaration.Groups[1].Value, CultureInfo.InvariantCulture);
                    entries.Clear();
                }
                else if (BatchEntry.Match(line) is { Success: true } entry)
                    entries[int.Parse(entry.Groups[1].Value, CultureInfo.InvariantCulture)] = entry.Groups[2].Value;
                else if (line.Contains("commandLists[")) return Unknown("Unsupported command list array layout.");

                if (!targetRecorded || !line.Contains("->ExecuteCommandLists(")) continue;
                var execute = ExecuteBatch.Match(line);
                if (!execute.Success) return Unknown("Unsupported command list submission.");
                int count = execute.Groups[1].Value == "_countof(commandLists)" ? batchSize
                    : int.Parse(execute.Groups[1].Value, CultureInfo.InvariantCulture);
                if (count > batchSize || count > entries.Count) return Unknown("Incomplete command list array.");
                for (int i = 0; i < count; i++)
                {
                    if (!entries.TryGetValue(i, out var id)) return Unknown("Incomplete command list array.");
                    if (id != listId) continue;
                    if (snapshot != null) return Unknown("The recording containing the event was submitted more than once.");
                    snapshot = new(currentSlots);
                    // Execute does not reset the recording. It can be submitted again with different descriptors.
                }
            }
        }
        return snapshot == null ? Unknown("No matching command list submission.") : new(ulong.Parse(heap, CultureInfo.InvariantCulture), snapshot, null);
    }

    private static string[]? ResolveInitFiles(string dir)
    {
        var init = Directory.GetFiles(dir, "FrameResources_*.cpp");
        if (init.Length == 1) return init;
        string master = Path.Combine(dir, "FrameResources.cpp");
        if (init.Length == 0 || !File.Exists(master)) return null;
        var order = File.ReadLines(master).Select(l => InitOrderCall.Match(l)).Where(m => m.Success).Select(m => m.Groups[1].Value).ToList();
        if (order.Count != init.Length || order.Distinct(StringComparer.Ordinal).Count() != order.Count) return null;
        var ordered = order.Select(n => Path.Combine(dir, $"FrameResources_{n}.cpp")).ToArray();
        return ordered.All(File.Exists) ? ordered : null;
    }
}
