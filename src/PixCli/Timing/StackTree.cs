using System.Text.Json.Nodes;

namespace PixCli.Timing;

/// <summary>
/// Weighted call-stack tree (pix-cli derivation over exact stack facts; no PIX numbers are
/// estimated): every input path adds its weights to each node it passes (inclusive) and to its last
/// node (exclusive). Used for the bottom-up / butterfly sample trees (T2.6), the switch-out stack
/// tree (T2.8) and the allocation stack tree (T1.14). Children are ordered by the first weight
/// (descending), then key (ordinal), so the output order is stable.
/// </summary>
public sealed class StackTree
{
    public sealed class Node
    {
        public required string Key;
        public required TimingSymbolizer.Frame? Frame;
        public long[] Inclusive = Array.Empty<long>();
        public long[] Exclusive = Array.Empty<long>();
        public readonly Dictionary<string, Node> Children = new(StringComparer.Ordinal);
    }

    private readonly string[] weightNames;
    public Node Root { get; }

    public StackTree(params string[] weightNames)
    {
        this.weightNames = weightNames;
        Root = NewNode("<root>", null);
    }

    private Node NewNode(string key, TimingSymbolizer.Frame? frame) => new()
    {
        Key = key,
        Frame = frame,
        Inclusive = new long[weightNames.Length],
        Exclusive = new long[weightNames.Length],
    };

    /// <summary>Adds one path (root-side first) with its weights. An optional group node is put above it.</summary>
    public void Add(IReadOnlyList<(string Key, TimingSymbolizer.Frame? Frame)> path, long[] weights, string? group = null)
    {
        var node = Root;
        Accumulate(Root.Inclusive, weights);
        if (group != null) node = Child(node, group, null, weights);
        if (path.Count == 0)
        {
            Accumulate(node.Exclusive, weights);
            return;
        }
        for (int i = 0; i < path.Count; i++)
        {
            node = Child(node, path[i].Key, path[i].Frame, weights);
            if (i == path.Count - 1) Accumulate(node.Exclusive, weights);
        }
    }

    private Node Child(Node parent, string key, TimingSymbolizer.Frame? frame, long[] weights)
    {
        if (!parent.Children.TryGetValue(key, out var c)) parent.Children[key] = c = NewNode(key, frame);
        Accumulate(c.Inclusive, weights);
        return c;
    }

    private static void Accumulate(long[] into, long[] w)
    {
        for (int i = 0; i < w.Length; i++) into[i] += w[i];
    }

    /// <summary>
    /// DFS flattening (nodeId, parentId, depth). Nodes whose first inclusive weight is below
    /// <paramref name="minWeight"/> are dropped; below <paramref name="maxDepth"/> children are cut
    /// (childrenOmitted). onHotPath marks the dominant path: from the root, the heaviest child of each
    /// node on the path (PIX "Expand hot region" drills the same way; ties by key).
    /// </summary>
    public List<JsonObject> Flatten(int maxDepth, long minWeight, long? percentBase, Func<Node, JsonObject>? extra = null)
    {
        var flat = new List<JsonObject>();
        int ordinal = 0;
        void Walk(Node n, int depth, int? parent, bool hot)
        {
            var kids = n.Children.Values.Where(c => c.Inclusive[0] >= minWeight)
                .OrderByDescending(c => c.Inclusive[0]).ThenBy(c => c.Key, StringComparer.Ordinal).ToList();
            for (int k = 0; k < kids.Count; k++)
            {
                var c = kids[k];
                int id = ordinal++;
                bool cut = depth >= maxDepth && c.Children.Count > 0;
                bool childHot = hot && k == 0;
                var o = new JsonObject
                {
                    ["nodeId"] = id,
                    ["parentId"] = parent,
                    ["depth"] = depth,
                    ["key"] = c.Key,
                    ["module"] = c.Frame?.Module,
                    ["function"] = c.Frame?.Function,
                    ["symbolStatus"] = c.Frame?.Status,
                };
                for (int w = 0; w < weightNames.Length; w++)
                {
                    o["inclusive" + Cap(weightNames[w])] = c.Inclusive[w];
                    o["exclusive" + Cap(weightNames[w])] = c.Exclusive[w];
                }
                o["inclusivePercent"] = percentBase is long b && b > 0 ? Math.Round(100.0 * c.Inclusive[0] / b, 3) : null;
                o["children"] = c.Children.Count;
                o["childrenOmitted"] = cut;
                o["onHotPath"] = childHot;
                if (extra != null) foreach (var kv in extra(c)) o[kv.Key] = kv.Value?.DeepClone();
                flat.Add(o);
                if (!cut) Walk(c, depth + 1, id, childHot);
            }
        }
        Walk(Root, 1, null, true);
        return flat;
    }

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
