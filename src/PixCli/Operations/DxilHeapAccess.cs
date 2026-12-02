using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PixCli.Operations;

/// <summary>Evaluate only literal i32 values and root DWORDs flowing into DXIL descriptor handles.
/// Each result is an instruction in the shader, including instructions with unresolved handles.</summary>
internal static class DxilHeapAccess
{
    private const string Value = @"(%\d+|-?\d+)";
    private static readonly Regex Assignment = new(@"^\s*(%\d+) = (.+)$");
    private static readonly Regex Binding = new(@"@dx\.op\.createHandleFromBinding\(i32 217, %dx\.types\.ResBind \{ i32 (\d+), i32 (\d+), i32 (\d+), i8 2 \}, i32 (\d+), i1 false\)");
    private static readonly Regex Annotation = new(@"@dx\.op\.annotateHandle\(i32 216, %dx\.types\.Handle (%\d+),");
    private static readonly Regex Cbuffer = new(@"@dx\.op\.cbufferLoadLegacy\.i32\(i32 59, %dx\.types\.Handle (%\d+), i32 (\d+)\)");
    private static readonly Regex Extract = new(@"^extractvalue %dx\.types\.CBufRet\.i32 (%\d+), ([0-3])\b");
    private static readonly Regex Binary = new(@"^(add|sub|mul|and|or|xor|shl|lshr)(?: (?:nuw|nsw|exact))* i32 " + Value + ", " + Value + @"(?=[,\s]|$)");
    private static readonly Regex Minimum = new(@"@dx\.op\.binary\.i32\(i32 40, i32 " + Value + ", i32 " + Value + @"\)");
    private static readonly Regex Heap = new(@"@dx\.op\.createHandleFromHeap\(i32 218, i32 " + Value + @", i1 false, i1 (?:true|false)\)");
    private static readonly Regex Access = new(@"@dx\.op\.(textureStore|textureLoad|textureGather\w*|bufferLoad|bufferStore|rawBufferLoad|rawBufferStore|sample\w*|atomicBinOp|atomicCompareExchange)(?:\.\w+)?\(i32 \d+, %dx\.types\.Handle (%\d+),");
    private static readonly Regex Threads = new(@"^;\s*NumThreads=\((\d+),(\d+),(\d+)\)");

    public static (List<JsonObject> Instructions, JsonArray? Threads) Read(string path, JsonArray roots, string stage)
    {
        var bindings = roots.Where(r => r?["stage"]?.GetValue<string>() == stage && r["pixFields"]?["shaderRegister"] != null
            && r["pixFields"]?["registerSpace"] != null && r["values"] is JsonArray)
            .ToLookup(r => (r!["pixFields"]!["shaderRegister"]!.ToString(), r["pixFields"]!["registerSpace"]!.ToString()), r => r!["values"]!.AsArray());
        var instructions = new List<JsonObject>();
        JsonArray? threads = null;
        var integers = new Dictionary<string, uint>();
        var cbvs = new Dictionary<string, JsonArray>();
        var loads = new Dictionary<string, (JsonArray Constants, uint Vector)>();
        var handles = new Dictionary<string, uint>();
        uint? Resolve(string s) => s.StartsWith('%') ? integers.TryGetValue(s, out var i) ? i : null
            : long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) && n >= int.MinValue && n <= uint.MaxValue ? unchecked((uint)n) : null;
        string? function = null;
        int lineNumber = 0;
        foreach (string line in File.ReadLines(path))
        {
            lineNumber++;
            if (Threads.Match(line) is { Success: true } t)
                threads = new JsonArray(t.Groups.Cast<Group>().Skip(1).Select(g => (JsonNode)JsonValue.Create(int.Parse(g.Value, CultureInfo.InvariantCulture))!).ToArray());
            if (line.StartsWith("define ", StringComparison.Ordinal))
            {
                function = Regex.Match(line, @"@([^ (]+)\(").Groups[1].Value;
                integers.Clear(); cbvs.Clear(); loads.Clear(); handles.Clear();
            }
            if (line.StartsWith('}')) function = null;
            if (function == null) continue;
            if (Access.Match(line) is { Success: true } access)
            {
                string op = access.Groups[1].Value;
                instructions.Add(new JsonObject { ["line"] = lineNumber, ["function"] = function, ["instruction"] = op,
                    ["role"] = op.Contains("Store") ? "write_candidate" : op.StartsWith("atomic") ? "read_modify_write_candidate" : "read_candidate",
                    ["descriptorIndex"] = handles.TryGetValue(access.Groups[2].Value, out uint h) ? h : null });
            }
            var assignment = Assignment.Match(line);
            if (!assignment.Success) continue;
            string id = assignment.Groups[1].Value, expr = assignment.Groups[2].Value;
            if (Binding.Match(expr) is { Success: true } bind && bind.Groups[1].Value == bind.Groups[2].Value && bind.Groups[1].Value == bind.Groups[4].Value)
            {
                var match = bindings[(bind.Groups[1].Value, bind.Groups[3].Value)].ToList();
                if (match.Count == 1) cbvs[id] = match[0];
            }
            else if (Annotation.Match(expr) is { Success: true } ann)
            {
                if (cbvs.TryGetValue(ann.Groups[1].Value, out var cb)) cbvs[id] = cb;
                if (handles.TryGetValue(ann.Groups[1].Value, out uint slot)) handles[id] = slot;
            }
            else if (Cbuffer.Match(expr) is { Success: true } load && cbvs.TryGetValue(load.Groups[1].Value, out var words)
                && uint.TryParse(load.Groups[2].Value, out uint vector)) loads[id] = (words, vector);
            else if (Extract.Match(expr) is { Success: true } ext && loads.TryGetValue(ext.Groups[1].Value, out var source))
            {
                long index = 4L * source.Vector + int.Parse(ext.Groups[2].Value, CultureInfo.InvariantCulture);
                if (index < source.Constants.Count && source.Constants[(int)index]?["index"]?.GetValue<int>() == index
                    && source.Constants[(int)index]?["uint32"] is JsonValue value)
                    integers[id] = value.GetValue<uint>();
            }
            else if (Binary.Match(expr) is { Success: true } bin && Resolve(bin.Groups[2].Value) is uint a && Resolve(bin.Groups[3].Value) is uint b)
            {
                uint? result = bin.Groups[1].Value switch { "add" => a + b, "sub" => a - b, "mul" => a * b, "and" => a & b,
                    "or" => a | b, "xor" => a ^ b, "shl" when b < 32 => a << (int)b, "lshr" when b < 32 => a >> (int)b, _ => null };
                if (result.HasValue) integers[id] = result.Value;
            }
            else if (Minimum.Match(expr) is { Success: true } min && Resolve(min.Groups[1].Value) is uint left && Resolve(min.Groups[2].Value) is uint right)
                integers[id] = Math.Min(left, right);
            else if (Heap.Match(expr) is { Success: true } heap && Resolve(heap.Groups[1].Value) is uint idx) handles[id] = idx;
        }
        return (instructions, threads);
    }
}
