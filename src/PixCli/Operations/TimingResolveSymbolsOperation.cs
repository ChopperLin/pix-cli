using System.Text.Json.Nodes;
using PixCli.Captures;
using PixCli.Contracts;
using PixCli.Timing;
using PixCli.Tools;

namespace PixCli.Operations;

/// <summary>
/// T1.5 (symbols): resolve callstack symbols of a timing capture with the official PIX API
/// (<c>IPixTimingCaptureDocument::ResolveSymbols</c> + <c>Save</c>, PIX 2610.28) and write the
/// symbolised capture to --out. PIX writes the symbols into the capture it opens, so it only ever
/// sees a run-local copy; the input is never modified. Read the result with timing.samples /
/// timing.sample-tree on --out. Per-module outcome is reported from the written tables.
/// </summary>
internal sealed class TimingResolveSymbolsOperation : IOperation
{
    public OperationSpec Spec { get; } = new(
        "timing.resolve-symbols",
        "Resolve callstack symbols of a timing capture (PIX API ResolveSymbols on a run-local copy) and write the symbolised capture to --out. Effectful: creates --out; reads PDBs from --pdb-path (and the symbol path only with --use-nt-symbol-path true).",
        "atom", "writesLocalArtifacts", "pix-api",
        new[]
        {
            TimingCommon.Capture,
            new ParameterSpec("out", "path", true, "Symbolised copy to write (.wpix). Its directory must exist; an existing file needs --overwrite true."),
            new ParameterSpec("overwrite", "bool", false, "Replace an existing --out (never the input).", "false"),
            new ParameterSpec("pdb-path", "string", false, "PDB search path handed to PIX (directories, ';'-separated). PIX also tries the PDB paths recorded in the capture."),
            new ParameterSpec("use-nt-symbol-path", "bool", false, "Also use _NT_SYMBOL_PATH (may contact symbol servers).", "false"),
            new ParameterSpec("include-kernel-symbols", "bool", false, "Resolve kernel modules too.", "false"),
            new ParameterSpec("include-source", "bool", false, "Resolve source file and line data.", "true"),
            new ParameterSpec("timeout-seconds", "int", false, "Bound for the PIX API host.", "600"),
            Page.CursorParameter, Page.LimitParameter,
        },
        new[] { "T1.5" });

    public JsonNode Execute(OperationContext context)
    {
        var page = Page.From(context);
        bool overwrite = PixtoolAtoms.GetBool(context, "overwrite", false);
        string outPath = PixtoolAtoms.ResolveOutFile(context, Spec.Name, overwrite);
        string capturePath = context.Args.Get("capture")!;
        var install = context.AdmittedInstall;
        var capture = CaptureFile.Identify(capturePath);
        capture.RequireKind(CaptureKind.SqliteCapture, Spec.Name);
        context.Provenance["capture"] = capture.ToKey();
        context.Provenance["source"] = "pix-api";
        context.Provenance["sourceSupport"] = "official (documented PIX API SDK: IPixTimingCaptureDocument::ResolveSymbols / Save); results read back through the timing SQLite tables";
        context.Provenance["effects"] = "writes --out (a symbolised copy); the input capture is never handed to PIX";

        long functionsBefore;
        using (var before = TimingDatabase.Open(capture, install)) functionsBefore = before.Scalar<long>("select count(*) from FunctionInformation");

        string runDir = context.Workspace.CreateRunDirectory(Spec.Name);
        context.Provenance["runDirectory"] = runDir;
        string copy = capture.CopyToRunDirectory(runDir);
        try
        {
            var request = new JsonObject
            {
                ["op"] = "timing.resolve-symbols",
                ["capture"] = Path.GetFullPath(copy),
                ["pdbSearchPath"] = context.Args.Get("pdb-path") ?? "",
                ["useNtSymbolPath"] = PixtoolAtoms.GetBool(context, "use-nt-symbol-path", false),
                ["includeKernelSymbols"] = PixtoolAtoms.GetBool(context, "include-kernel-symbols", false),
                ["includeSourceData"] = PixtoolAtoms.GetBool(context, "include-source", true),
            };
            var timeout = TimeSpan.FromSeconds(context.GetInt("timeout-seconds", 600, 5, 7200));
            var host = new ApiHostRunner(install, runDir).Run("resolve-symbols", request, timeout);
            context.Provenance["apiHost"] = host.Invocation.DeepClone();
            foreach (var side in new[] { "-wal", "-journal" })
                if (File.Exists(copy + side))
                    throw new PixCliException(ErrorCodes.ArtifactInvalid, $"PIX left {Path.GetFileName(copy + side)} next to the symbolised copy; it was not finalised.");

            var written = CaptureFile.Identify(copy);
            List<JsonObject> modules;
            long functionsAfter, title;
            using (var db = TimingDatabase.Open(written, install))
            {
                functionsAfter = db.Scalar<long>("select count(*) from FunctionInformation");
                title = TimingTrack.TitlePid(db);
                modules = ModuleOutcome(db, title, request["includeKernelSymbols"]!.GetValue<bool>());
            }

            bool replaced = File.Exists(outPath);
            File.Move(copy, outPath, overwrite);
            capture.VerifyUnchanged();
            var result = page.Apply(modules, m => m, "modules");
            result["input"] = capture.ToKey();
            result["output"] = CaptureFile.Identify(outPath).ToKey();
            result["replacedExisting"] = replaced;
            result["functionRows"] = new JsonObject { ["before"] = functionsBefore, ["after"] = functionsAfter };
            result["modulesByStatus"] = new JsonObject(modules.GroupBy(m => m["status"]!.GetValue<string>()).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new KeyValuePair<string, JsonNode?>(g.Key, g.Count())));
            result["titlePid"] = title;
            result["settings"] = host.Data["settings"]?.DeepClone();
            result["pixStatus"] = host.Data["statusMessages"]?.DeepClone();
            result["timings"] = host.Data["timings"]?.DeepClone();
            result["note"] = "modules: images of the title process plus kernel images (pid 0). status resolved = the copy holds functions for the module; " +
                             "pdb-not-found = PDB identity recorded but no symbols written (PDB not on the search path or mismatched); no-pdb-identity = no CodeView record captured; not-requested = kernel image without --include-kernel-symbols true. " +
                             "Use --out with timing.samples / timing.sample-tree.";
            return result;
        }
        finally
        {
            PixtoolAtoms.TryDelete(copy);
        }
    }

    private static List<JsonObject> ModuleOutcome(TimingDatabase db, long titlePid, bool kernelRequested)
    {
        var functions = db.Rows("select ModuleId, count(*) n from FunctionInformation group by ModuleId")
            .ToDictionary(r => TimingCommon.L(r["ModuleId"]), r => TimingCommon.L(r["n"]));
        var lines = db.Rows("select ModuleId, count(*) n from SourceLine group by ModuleId")
            .ToDictionary(r => TimingCommon.L(r["ModuleId"]), r => TimingCommon.L(r["n"]));
        return db.Rows(@"select i.OSProcessId pid, i.ModuleId m, s.Value path, d.Value pdb from Images i
                         left join Strings s on s.Id = i.FilePathId left join Modules mo on mo.Id = i.ModuleId left join Strings d on d.Id = mo.PDBPathId
                         where i.OSProcessId in ($t, 0) order by i.OSProcessId desc, s.Value", ("$t", titlePid))
            .GroupBy(r => (TimingCommon.L(r["pid"]), r["path"] as string)).Select(g => g.First())
            .Select(r =>
            {
                long? mid = r["m"] is null ? null : TimingCommon.L(r["m"]);
                long n = mid is long id ? functions.GetValueOrDefault(id) : 0;
                return new JsonObject
                {
                    ["pid"] = TimingCommon.L(r["pid"]),
                    ["image"] = r["path"] as string,
                    ["moduleId"] = mid,
                    ["pdbPath"] = r["pdb"] as string,
                    ["functions"] = mid == null ? null : n,
                    ["sourceLines"] = mid is long l ? lines.GetValueOrDefault(l) : null,
                    ["status"] = n > 0 ? "resolved" : TimingCommon.L(r["pid"]) == 0 && !kernelRequested ? "not-requested" : mid == null ? "no-pdb-identity" : "pdb-not-found",
                };
            }).ToList();
    }
}
