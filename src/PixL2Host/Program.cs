// pix-l2-host: executes exactly one L2 request (PIX's own engine requests, hosted headless) and
// writes one JSON response file. Contract (schema pix-l2-host/0.1):
//
//   pix-l2-host --pix-dir <dir> --expect-build <WinPIX_release_...> --request <req.json> --response <resp.json>
//
// The request names a capture the caller has already copied into its run directory; the host
// never sees the caller's original. Stdout is unused (Console.Out goes to stderr: PIX writes
// exception text there). Exit code 0 = response with ok=true, 1 = response with ok=false, anything
// else (native crash, hang killed by the caller) = no trustworthy response.
//
// Invariants (AGENTS.md rule 13, survey "L2 on PIX 2610.28"): exact build or fail closed; PIX types
// are touched only after the install-directory resolver is in place; never exactly one
// command-line argument (PIX forwards it to a running GUI); LayoutManager detached before any
// document opens; capture identity preflighted before OpenDocument (its failure path never
// completes); every dispatcher call bounded; one analysis per machine (shared mutex).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PixL2Host;

internal sealed class HostException(string code, string message, JsonObject? details = null) : Exception(message)
{
    public string Code { get; } = code;
    public JsonObject? Details { get; } = details;
}

internal static class Program
{
    public const string Schema = "pix-l2-host/0.1";

    /// <summary>Files whose build tag must equal --expect-build exactly.</summary>
    private static readonly string[] PinnedFiles = { "Microsoft.PIX.UI.dll", "Microsoft.PIX.Core.dll", "WinPixEngineHost.exe", "Microsoft.PIX.TimingCaptures.dll", "PixStorage.dll" };

    /// <summary>Loaded but carrying no version resource (2610.28): identified by SHA-256 only.</summary>
    private static readonly string[] HashedFiles = { "Microsoft.PIX.Engine.Typedefs.dll" };

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string path);

    private static int Main(string[] args)
    {
        var stderr = new StreamWriter(Console.OpenStandardError()) { AutoFlush = true };
        Console.SetOut(stderr);
        var a = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i + 1 < args.Length; i += 2)
            if (args[i].StartsWith("--", StringComparison.Ordinal)) a[args[i][2..]] = args[i + 1];
        if (!a.TryGetValue("response", out var responsePath))
        {
            stderr.WriteLine("--response is required");
            return 2;
        }

        var response = new JsonObject { ["schema"] = Schema };
        var sw = Stopwatch.StartNew();
        try
        {
            string pixDir = Required(a, "pix-dir");
            string expectBuild = Required(a, "expect-build");
            var request = JsonNode.Parse(File.ReadAllText(Required(a, "request")))!.AsObject();
            response["pixL2"] = PrepareRuntime(pixDir, expectBuild);
            response["data"] = request["op"]?.GetValue<string>() == "host.check"
                ? new JsonObject { ["started"] = true } : Requests.Execute(request);
            response["ok"] = true;
        }
        catch (HostException ex)
        {
            response["ok"] = false;
            response["error"] = new JsonObject { ["code"] = ex.Code, ["message"] = ex.Message, ["details"] = ex.Details };
        }
        catch (Exception ex)
        {
            response["ok"] = false;
            response["error"] = new JsonObject { ["code"] = "host.internal", ["message"] = ex.ToString() };
        }
        response["elapsedMs"] = sw.ElapsedMilliseconds;

        string tmp = responsePath + ".tmp";
        File.WriteAllText(tmp, response.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
        File.Move(tmp, responsePath, overwrite: true);
        EngineReaper.ReapChildren(); // only after the response is on disk; no-op unless a no-analysis session asked for it
        stderr.Flush();
        // PIX leaves background threads (engine pumps, flight recorder): never wait for them.
        Environment.Exit(response["ok"]!.GetValue<bool>() ? 0 : 1);
        return 0;
    }

    private static JsonObject PrepareRuntime(string pixDir, string expectBuild)
    {
        var identity = new JsonObject { ["pixDir"] = pixDir };
        foreach (var name in PinnedFiles)
        {
            string path = Path.Combine(pixDir, name);
            if (!File.Exists(path)) throw new HostException("host.incomplete", $"{name} not found in {pixDir}.");
            var v = FileVersionInfo.GetVersionInfo(path);
            identity[name] = new JsonObject { ["fileVersion"] = v.FileVersion, ["buildTag"] = v.Comments };
            if (!string.Equals(v.Comments, expectBuild, StringComparison.Ordinal))
                throw new HostException("host.build_mismatch", $"{name} is {v.Comments}, expected exactly {expectBuild}.", identity);
        }
        foreach (var name in HashedFiles)
        {
            string path = Path.Combine(pixDir, name);
            if (!File.Exists(path)) throw new HostException("host.incomplete", $"{name} not found in {pixDir}.");
            using var f = File.OpenRead(path);
            identity[name] = new JsonObject { ["sha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(f)), ["bytes"] = f.Length };
        }
        SetDllDirectory(pixDir);
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            string p = Path.Combine(pixDir, name.Name + ".dll");
            return File.Exists(p) ? ctx.LoadFromAssemblyPath(p) : null;
        };
        return identity;
    }

    private static string Required(Dictionary<string, string> a, string key) =>
        a.TryGetValue(key, out var v) ? v : throw new HostException("host.usage", $"--{key} is required.");
}
