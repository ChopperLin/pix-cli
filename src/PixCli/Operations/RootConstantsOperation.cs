using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PixCli.Contracts;

namespace PixCli.Operations;

/// <summary>
/// G2.12: PIX's Root constants viewer at one work item: for every root-constant binding PIX lists
/// there (stage, root signature, parameter index), the values PIX shows, as 32-bit words (PIX's
/// text "float (int) (0xhex)" is kept; uint/int/float are decoded from the hex, exactly).
/// PIX_OP_GET_ACTIVE_RESOURCES_LIST + PIX_OP_VIEW_ROOT_CONSTANTS, no replay. The official PIX
/// API's IPixRootConstants::GetValue answers E_INVALIDARG for every index, statically and with a
/// running analysis (2610.28, fixture), so this is L2.
/// </summary>
internal sealed class GpuRootConstantsOperation : IOperation
{
    private static readonly Regex Word = new(@"\(0x([0-9A-Fa-f]{1,8})\)\s*$", RegexOptions.CultureInvariant);

    public OperationSpec Spec { get; } = new(
        "gpu.root-constants",
        "Root constant values at one work item: per root-constant binding (stage, root signature, parameter index, register) the 32-bit values PIX shows, decoded as uint/int/float. L2 (PIX internal request, build-pinned). No replay.",
        "atom", "launchesProcesses", GpuL2.Source,
        new[]
        {
            GpuPixtool.Capture, GlobalIdTarget.GlobalId, GlobalIdTarget.ExpectName,
            new ParameterSpec("analysis-flags", "list", false, "Only ignore-incompatibilities."),
            GpuPixtool.Timeout,
        },
        new[] { "G2.12" });

    public JsonNode Execute(OperationContext context)
    {
        GpuL2.Label(context, "PIX_OP_GET_ACTIVE_RESOURCES_LIST + PIX_OP_VIEW_ROOT_CONSTANTS (ViewRootConstantsRequest)");
        bool ignore = GpuL2.IgnoreIncompatibilities(context);
        using var run = GpuPixtool.Prepare(context, Spec.Name);
        var index = GpuL2.GlobalIdIndex(context, run);
        GpuL2.LabelEventSource(context);
        var ev = GlobalIdTarget.Resolve(context, run, index, "global-id", out uint gid);
        var data = GpuL2.Request(context, run, "root-constants", new JsonObject
        {
            ["op"] = "gpu.root-constants", ["globalId"] = gid, ["startAnalysis"] = false, ["ignoreIncompatibilities"] = ignore,
        });
        var constants = data["rootConstants"]!.AsArray().Select(c => (JsonNode)Row(c!.AsObject())).ToArray();
        return new JsonObject
        {
            ["event"] = ev,
            ["rootConstantCount"] = constants.Length,
            ["rootConstants"] = new JsonArray(constants),
            ["session"] = data["session"]?.DeepClone(),
            ["note"] = "Values as PIX's Root constants viewer shows them; an empty list means PIX lists no root-constant binding at this work item. "
                + "A value PIX shows as text without a hex word (e.g. '<Not set>') keeps uint32 null.",
        };
    }

    private static JsonObject Row(JsonObject c)
    {
        var b = c["binding"]!.AsObject();
        var rs = b["rootSignatureSource"] as JsonObject;
        var o = new JsonObject
        {
            ["stage"] = b["stage"]!.DeepClone(),
            ["stageIndex"] = b["stageIndex"]!.DeepClone(),
            ["slotLabel"] = b["slotLabel"]!.DeepClone(),
            ["shaderName"] = b["shaderName"]!.DeepClone(),
            ["bound"] = b["bound"]!.DeepClone(),
            ["referenced"] = b["referenced"]!.DeepClone(),
            ["rootSignatureApiObjectId"] = rs?["rootSignatureApiObjectId"]?.DeepClone(),
            ["rootParameterIndex"] = rs?["parameterIndex"]?.DeepClone(),
        };
        if (c["error"] is JsonObject err)
        {
            o["error"] = err.DeepClone();
            return o;
        }
        var elements = c["elements"]!.AsArray().Select(e => e!.AsObject()).ToList();
        var fields = new JsonObject();
        o["pixFields"] = fields;
        foreach (var e in elements.Where(e => e["level"]!.GetValue<int>() == 1 && e["name"]!.GetValue<string>() != "Values"))
            fields[Camel(e["name"]!.GetValue<string>())] = e["value"]?.DeepClone();
        int valuesAt = elements.FindIndex(e => e["level"]!.GetValue<int>() == 1 && e["name"]!.GetValue<string>() == "Values");
        var values = new JsonArray();
        if (valuesAt >= 0)
        {
            foreach (var e in elements.Skip(valuesAt + 1).TakeWhile(e => e["level"]!.GetValue<int>() >= 2).Where(e => e["level"]!.GetValue<int>() == 2))
            {
                string text = e["value"]?.ToString() ?? "";
                var m = Word.Match(text);
                uint? word = m.Success ? uint.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture) : null;
                float? f = word is uint w ? BitConverter.UInt32BitsToSingle(w) : null;
                values.Add(new JsonObject
                {
                    ["index"] = int.TryParse(e["name"]!.GetValue<string>(), NumberStyles.None, CultureInfo.InvariantCulture, out int i) ? i : null,
                    ["uint32"] = word,
                    ["int32"] = word is uint w2 ? unchecked((int)w2) : null,
                    ["float"] = f is float fv && float.IsFinite(fv) ? fv : null,
                    ["floatText"] = f is float fv2 && !float.IsFinite(fv2) ? fv2.ToString(CultureInfo.InvariantCulture) : null,
                    ["pixText"] = text,
                });
            }
        }
        o["values"] = values;
        o["pixElements"] = elements.Count;
        return o;
    }

    private static string Camel(string s) => s.Length == 0 ? s : char.ToLowerInvariant(s[0]) + s[1..].Replace(" ", "");
}
