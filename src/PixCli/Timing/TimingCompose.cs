using System.Globalization;
using System.Text.Json.Nodes;
using PixCli.Cli;
using PixCli.Contracts;
using PixCli.Operations;

namespace PixCli.Timing;

/// <summary>
/// Wrapper plumbing (AGENTS.md rule 4): a wrapper calls the public timing atoms with explicit
/// arguments and joins/filters/compares their results; it creates no facts of its own. Every atom
/// call is recorded in the wrapper's provenance.
/// </summary>
public static class TimingCompose
{
    private static readonly string[] Inherited = { "workspace", "pix-dir" };

    public static JsonObject Call(OperationContext parent, string operation, IDictionary<string, string?> options)
    {
        var op = OperationCatalog.Find(operation) ?? throw new PixCliException(ErrorCodes.Internal, $"Wrapper refers to unknown atom {operation}.");
        var opts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var k in Inherited)
            if (parent.Args.Get(k) is { } v) opts[k] = v;
        foreach (var (k, v) in options)
            if (v != null) opts[k] = v;
        var child = new OperationContext { Args = new ParsedArgs { Operation = operation, Options = opts } };
        var data = op.Execute(child) as JsonObject ?? throw new PixCliException(ErrorCodes.Internal, $"{operation} returned no object.");
        if (parent.Provenance["atoms"] is not JsonArray calls) parent.Provenance["atoms"] = calls = new JsonArray();
        calls.Add(new JsonObject
        {
            ["operation"] = operation,
            ["arguments"] = new JsonObject(opts.Where(kv => kv.Key != "workspace").Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, kv.Value))),
        });
        if (parent.Provenance["capture"] == null && child.Provenance["capture"] is { } cap) parent.Provenance["capture"] = cap.DeepClone();
        if (parent.Provenance["pix"] == null && child.Provenance["pix"] is { } pix) parent.Provenance["pix"] = pix.DeepClone();
        return data;
    }

    /// <summary>All pages of a paged atom; returns the items and the first page's other fields.</summary>
    public static (List<JsonObject> Items, JsonObject First) CallAll(OperationContext parent, string operation, string itemsName, IDictionary<string, string?> options)
    {
        var items = new List<JsonObject>();
        JsonObject? first = null;
        string? cursor = null;
        while (true)
        {
            var o = new Dictionary<string, string?>(options) { ["limit"] = Page.MaxLimit.ToString(CultureInfo.InvariantCulture), ["cursor"] = cursor };
            var page = Call(parent, operation, o);
            first ??= page;
            if (page[itemsName] is JsonArray arr) items.AddRange(arr.Select(x => x!.AsObject()));
            cursor = page["nextCursor"]?.GetValue<string>();
            if (cursor == null) return (items, first);
        }
    }

    /// <summary>The window arguments of the wrapper, forwarded verbatim to every atom.</summary>
    public static Dictionary<string, string?> WindowArgs(OperationContext context, string capture) => new()
    {
        ["capture"] = capture,
        ["range"] = context.Args.Get("range"),
        ["begin-ns"] = context.Args.Get("begin-ns"),
        ["end-ns"] = context.Args.Get("end-ns"),
    };

    public static Dictionary<string, string?> With(this Dictionary<string, string?> d, string key, string? value)
    {
        var c = new Dictionary<string, string?>(d) { [key] = value };
        return c;
    }
}
