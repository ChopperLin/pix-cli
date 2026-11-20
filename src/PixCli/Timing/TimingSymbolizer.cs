using System.Text.Json.Nodes;
using PixCli.Operations;

namespace PixCli.Timing;

/// <summary>
/// Callstacks and their symbols from a timing capture, all from plain tables:
/// <c>Stacks(Id, NumFrames, Addresses)</c> (little-endian uint64 per frame, leaf first: kernel frames
/// then user frames, the order PIX's MCP server returns), <c>Images</c> (per-process load address,
/// size and lifetime; kernel images under OSProcessId 0), <c>Modules</c> (PE/PDB identity) and
/// <c>FunctionInformation</c> / <c>SourceLine</c>, which PIX fills when symbols are resolved
/// (IPixTimingCaptureDocument::ResolveSymbols, or the GUI) and saved into the capture.
/// Nothing is looked up outside the capture.
///
/// Per-frame symbol status (AGENTS.md rule 9):
/// resolved | no-function-at-address (module has symbols, address not covered) |
/// symbols-not-in-capture (module has a PDB identity but the capture holds no symbols for it:
/// unresolved or PDB not found) | no-pdb-identity (the image has no Modules row: no CodeView record
/// was captured) | no-image (address inside no image of the process or the kernel).
/// </summary>
public sealed class TimingSymbolizer
{
    private sealed record Image(ulong Base, ulong Size, long Load, long Unload, long? ModuleId, string Path, long Pid);
    private sealed record Function(long Offset, long Size, string Name);
    private sealed record Line(long Offset, long Length, long LineStart, string? File);

    private readonly TimingDatabase db;
    private readonly Dictionary<long, List<Image>> imagesByPid = new();
    private readonly Dictionary<long, Function[]> functions = new();
    private readonly Dictionary<long, Line[]> lines = new();
    private readonly Dictionary<long, (int NumFrames, ulong[] Addresses)?> stacks = new();
    private readonly HashSet<long> modulesWithFunctions;
    private readonly Dictionary<long, JsonObject> modules = new();

    public long FunctionRows { get; }

    public TimingSymbolizer(TimingDatabase db)
    {
        this.db = db;
        FunctionRows = db.Scalar<long>("select count(*) from FunctionInformation");
        modulesWithFunctions = db.Rows("select distinct ModuleId from FunctionInformation").Select(r => TimingCommon.L(r["ModuleId"])).ToHashSet();
        foreach (var r in db.Rows(@"select m.Id, p.Value pe, d.Value pdb, hex(m.PDBGuid) guid, m.PDBAge age from Modules m
                                    left join Strings p on p.Id = m.PEPathId left join Strings d on d.Id = m.PDBPathId"))
        {
            modules[TimingCommon.L(r["Id"])] = new JsonObject
            {
                ["moduleId"] = TimingCommon.L(r["Id"]),
                ["pe"] = r["pe"] as string,
                ["pdbPath"] = r["pdb"] as string,
                ["pdbGuid"] = r["guid"] as string,
                ["pdbAge"] = r["age"] is null ? null : TimingCommon.L(r["age"]),
                ["functionsInCapture"] = modulesWithFunctions.Contains(TimingCommon.L(r["Id"])),
            };
        }
    }

    public JsonObject CaptureSymbolState() => new()
    {
        ["functionRows"] = FunctionRows,
        ["modulesWithSymbols"] = modulesWithFunctions.Count,
        ["modules"] = modules.Count,
        ["state"] = FunctionRows == 0 ? "no-symbols-in-capture" : "symbols-in-capture",
        ["note"] = FunctionRows == 0
            ? "The capture holds no resolved symbols; frames carry module + RVA only. Run timing.resolve-symbols (writes a symbolized copy to --out) and query that copy."
            : "Symbols come from the capture itself (resolved and saved earlier); modules without them stay unresolved.",
    };

    /// <summary>Decoded addresses of a stack id, or null when the id is not in Stacks.</summary>
    public ulong[]? Addresses(long stackId)
    {
        if (!stacks.TryGetValue(stackId, out var s))
        {
            Prefetch(new[] { stackId });
            s = stacks[stackId];
        }
        return s?.Addresses;
    }

    /// <summary>Loads many stack ids with one query per 500 ids.</summary>
    public void Prefetch(IEnumerable<long> stackIds)
    {
        var missing = stackIds.Where(id => !stacks.ContainsKey(id)).Distinct().ToList();
        foreach (var chunk in missing.Chunk(500))
        {
            foreach (var id in chunk) stacks[id] = null;
            foreach (var r in db.Rows($"select Id, NumFrames, Addresses from Stacks where Id in ({TimingTrack.InList(chunk)})"))
            {
                int n = (int)TimingCommon.L(r["NumFrames"]);
                var blob = r["Addresses"] as byte[] ?? Array.Empty<byte>();
                int count = Math.Min(n, blob.Length / 8);
                var a = new ulong[count];
                for (int i = 0; i < count; i++) a[i] = BitConverter.ToUInt64(blob, i * 8);
                stacks[TimingCommon.L(r["Id"])] = (n, a);
            }
        }
    }

    public sealed record Frame(ulong Address, string? Module, string? ModulePath, long? ModuleId, long? Rva, string? Function, string? SourceFile, long? SourceLine, string Status)
    {
        public bool Kernel => TimingTrack.IsKernelAddress(Address);

        /// <summary>Grouping key for trees: module!function, or module!&lt;unresolved&gt; when no function is known.</summary>
        public string Key => (Module ?? "<no-image>") + "!" + (Function ?? "<unresolved>");

        public JsonObject ToJson() => new()
        {
            ["address"] = "0x" + Address.ToString("x"),
            ["kernel"] = Kernel,
            ["module"] = Module,
            ["rva"] = Rva is long r ? "0x" + r.ToString("x") : null,
            ["function"] = Function,
            ["sourceFile"] = SourceFile,
            ["sourceLine"] = SourceLine,
            ["symbolStatus"] = Status,
        };
    }

    public Frame Resolve(long pid, ulong address, long timestamp)
    {
        var img = FindImage(TimingTrack.IsKernelAddress(address) ? 0 : pid, address, timestamp)
                  ?? (TimingTrack.IsKernelAddress(address) ? null : FindImage(0, address, timestamp));
        if (img == null) return new Frame(address, null, null, null, null, null, null, null, "no-image");
        string module = System.IO.Path.GetFileName(img.Path);
        long rva = (long)(address - img.Base);
        if (img.ModuleId is not long mid) return new Frame(address, module, img.Path, null, rva, null, null, null, "no-pdb-identity");
        if (!modulesWithFunctions.Contains(mid)) return new Frame(address, module, img.Path, mid, rva, null, null, null, "symbols-not-in-capture");
        var f = Lookup(Functions(mid), rva, x => x.Offset, x => x.Size);
        if (f == null) return new Frame(address, module, img.Path, mid, rva, null, null, null, "no-function-at-address");
        var l = Lookup(Lines(mid), rva, x => x.Offset, x => Math.Max(1, x.Length));
        return new Frame(address, module, img.Path, mid, rva, f.Name, l?.File, l?.LineStart, "resolved");
    }

    private Image? FindImage(long pid, ulong address, long t)
    {
        if (!imagesByPid.TryGetValue(pid, out var list))
        {
            list = db.Rows(@"select i.PELoadAddress b, i.LoadSize n, i.LoadTimestamp lt, i.UnloadTimestamp ut, i.ModuleId m, s.Value path
                             from Images i left join Strings s on s.Id = i.FilePathId where i.OSProcessId = $p", ("$p", pid))
                .Select(r => new Image((ulong)TimingCommon.L(r["b"]), (ulong)TimingCommon.L(r["n"]),
                    r["lt"] is null ? long.MinValue : TimingCommon.L(r["lt"]),
                    r["ut"] is null || TimingCommon.L(r["ut"]) == 0 ? long.MaxValue : TimingCommon.L(r["ut"]),
                    r["m"] is null ? null : TimingCommon.L(r["m"]), r["path"] as string ?? "", pid)).ToList();
            imagesByPid[pid] = list;
        }
        Image? best = null;
        foreach (var i in list)
        {
            if (address < i.Base || address - i.Base >= i.Size) continue;
            if (t < i.Load || t > i.Unload) continue;
            best = i;
            break;
        }
        return best;
    }

    private Function[] Functions(long moduleId)
    {
        if (!functions.TryGetValue(moduleId, out var f))
        {
            f = db.Rows(@"select f.Offset o, f.Size n, s.Value name from FunctionInformation f left join SymbolStrings s on s.Id = f.DecoratedNameId
                          where f.ModuleId = $m order by f.Offset", ("$m", moduleId))
                .Select(r => new Function(TimingCommon.L(r["o"]), TimingCommon.L(r["n"]), r["name"] as string ?? "")).ToArray();
            functions[moduleId] = f;
        }
        return f;
    }

    private Line[] Lines(long moduleId)
    {
        if (!lines.TryGetValue(moduleId, out var l))
        {
            l = db.Rows(@"select l.Offset o, l.Length n, l.LineStart ls, s.Value file from SourceLine l
                          left join SourceFile f on f.Id = l.SourceFileId left join SymbolStrings s on s.Id = f.SourceFileNameId
                          where l.ModuleId = $m order by l.Offset", ("$m", moduleId))
                .Select(r => new Line(TimingCommon.L(r["o"]), TimingCommon.L(r["n"]), TimingCommon.L(r["ls"]), r["file"] as string)).ToArray();
            lines[moduleId] = l;
        }
        return l;
    }

    /// <summary>The entry with the greatest start &lt;= value whose [start, start + size) contains value.</summary>
    private static T? Lookup<T>(T[] sorted, long value, Func<T, long> start, Func<T, long> size) where T : class
    {
        int lo = 0, hi = sorted.Length - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (start(sorted[mid]) <= value) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        if (found < 0) return null;
        var e = sorted[found];
        return value < start(e) + size(e) ? e : null;
    }

    /// <summary>The frames of a stack (leaf first), or null when the stack id is unknown.</summary>
    public List<Frame>? Decode(long pid, long stackId, long timestamp)
    {
        var a = Addresses(stackId);
        return a?.Select(x => Resolve(pid, x, timestamp)).ToList();
    }

    public JsonObject? Module(long moduleId) => modules.TryGetValue(moduleId, out var m) ? m : null;
}
