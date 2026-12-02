// pix-api-host: executes exactly one request against the official PIX API and writes one JSON
// response file. Contract (schema pix-api-host/0.1):
//
//   pix-api-host --pix-dir <dir> --expect-build <WinPIX_release_...> --request <req.json> --response <resp.json>
//
// The request names a capture path that the caller has already copied into its run directory;
// the host never sees the caller's original file. Stdout is unused (Console.Out goes to stderr).
// Exit code 0 = response written with ok=true, 1 = response written with ok=false, anything else
// (including a native crash) = no trustworthy response.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PixApiHost;

internal sealed class HostException(string code, string message, JsonObject? details = null) : Exception(message)
{
    public string Code { get; } = code;
    public JsonObject? Details { get; } = details;
}

internal static class Program
{
    public const string Schema = "pix-api-host/0.1";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string path);

    private static int Main(string[] args)
    {
        Console.SetOut(Console.Error);
        var a = ParseArgs(args);
        if (!a.TryGetValue("response", out var responsePath))
        {
            Console.Error.WriteLine("--response is required");
            return 2;
        }

        var response = new JsonObject { ["schema"] = Schema };
        var sw = Stopwatch.StartNew();
        try
        {
            string pixDir = Required(a, "pix-dir");
            string expectBuild = Required(a, "expect-build");
            var request = JsonNode.Parse(File.ReadAllText(Required(a, "request")))!.AsObject();
            response["pixApi"] = PrepareRuntime(pixDir, expectBuild);
            response["data"] = request["op"]?.GetValue<string>() == "host.check"
                ? new JsonObject { ["started"] = true } : Requests.Execute(request);
            response["ok"] = true;
        }
        catch (HostException ex)
        {
            response["ok"] = false;
            response["error"] = new JsonObject { ["code"] = ex.Code, ["message"] = ex.Message, ["details"] = ex.Details };
        }
        catch (COMException ex)
        {
            response["ok"] = false;
            response["error"] = new JsonObject
            {
                ["code"] = "api.call_failed",
                ["message"] = ex.Message,
                ["details"] = new JsonObject { ["hresult"] = $"0x{ex.HResult:X8}", ["stack"] = ex.StackTrace },
            };
        }
        catch (Exception ex)
        {
            response["ok"] = false;
            response["error"] = new JsonObject { ["code"] = "host.internal", ["message"] = ex.ToString() };
        }
        if (AnalysisSession.AppliedPowerState is { } power) response["analysisPowerState"] = power.DeepClone();
        response["elapsedMs"] = sw.ElapsedMilliseconds;

        string tmp = responsePath + ".tmp";
        File.WriteAllText(tmp, response.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
        File.Move(tmp, responsePath, overwrite: true);
        return response["ok"]!.GetValue<bool>() ? 0 : 1;
    }

    /// <summary>Loads pixapi.dll / PixApiCsExt.dll from the given install and fails closed on any other build.</summary>
    private static JsonObject PrepareRuntime(string pixDir, string expectBuild)
    {
        var identity = new JsonObject { ["pixDir"] = pixDir };
        foreach (var name in new[] { "pixapi.dll", "PixApiCsExt.dll" })
        {
            string path = Path.Combine(pixDir, name);
            if (!File.Exists(path)) throw new HostException("host.incomplete", $"{name} not found in {pixDir}.");
            var v = FileVersionInfo.GetVersionInfo(path);
            identity[name] = new JsonObject { ["fileVersion"] = v.FileVersion, ["buildTag"] = v.Comments };
            if (!string.Equals(v.Comments, expectBuild, StringComparison.Ordinal))
                throw new HostException("host.build_mismatch", $"{name} is {v.Comments}, expected exactly {expectBuild}.", identity);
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

    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i + 1 < args.Length; i += 2)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) break;
            d[args[i][2..]] = args[i + 1];
        }
        return d;
    }
}
