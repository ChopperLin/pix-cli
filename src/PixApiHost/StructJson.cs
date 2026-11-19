using System.Reflection;
using System.Text.Json.Nodes;

namespace PixApiHost;

/// <summary>
/// Serialises CsWin32-projected D3D12/PIX value types field by field: enums as their names
/// (flags as "A | B"), numbers as numbers, nested structs recursively, pointers and handles
/// omitted (they are process-local and meaningless to a caller).
/// </summary>
internal static class StructJson
{
    public static JsonNode? From(object? value, int depth = 0)
    {
        if (value == null) return null;
        var t = value.GetType();
        if (depth > 6) return JsonValue.Create(t.Name);
        if (t.IsEnum) return JsonValue.Create(EnumName(value, t));
        switch (value)
        {
            case bool b: return JsonValue.Create(b);
            case byte or sbyte or short or ushort or int or uint or long or ulong:
                return JsonValue.Create(Convert.ToDecimal(value));
            case float f: return float.IsFinite(f) ? JsonValue.Create(f) : JsonValue.Create(f.ToString("R"));
            case double d: return double.IsFinite(d) ? JsonValue.Create(d) : JsonValue.Create(d.ToString("R"));
            case string s: return JsonValue.Create(s);
        }
        if (t.FullName is "Windows.Win32.Foundation.BOOL" or "Microsoft.PIX.BOOL")
            return JsonValue.Create(Convert.ToInt32(t.GetField("Value")?.GetValue(value) ?? 0) != 0);
        if (t.Name is "PCWSTR" or "PCSTR" or "PWSTR" or "PSTR") return JsonValue.Create(value.ToString());
        if (t.IsPointer || t == typeof(IntPtr) || t == typeof(UIntPtr)) return null;
        if (!t.IsValueType) return JsonValue.Create(t.Name);
        if (InlineArray(value, t, depth) is { } arr) return arr;

        var o = new JsonObject();
        foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            if (f.FieldType.IsPointer || f.FieldType == typeof(IntPtr) || f.FieldType == typeof(UIntPtr)) continue;
            object? v;
            try { v = f.GetValue(value); }
            catch (Exception) { continue; }
            o[f.Name] = From(v, depth + 1);
        }
        return o;
    }

    /// <summary>CsWin32 fixed buffers (e.g. <c>__float_4</c>) expose Length and an int indexer.</summary>
    private static JsonArray? InlineArray(object value, Type t, int depth)
    {
        var length = t.GetProperty("Length", BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);
        var item = t.GetProperty("Item", BindingFlags.Public | BindingFlags.Instance, null, null, new[] { typeof(int) }, null);
        if (length == null || item == null || length.PropertyType != typeof(int)) return null;
        int n = (int)length.GetValue(length.GetMethod!.IsStatic ? null : value)!;
        var arr = new JsonArray();
        for (int i = 0; i < n && i < 256; i++) arr.Add(From(item.GetValue(value, new object[] { i }), depth + 1));
        return arr;
    }

    private static string EnumName(object value, Type t)
    {
        string s = value.ToString() ?? "";
        // Flags render as "A, B"; keep the D3D spelling "A | B".
        return t.IsDefined(typeof(FlagsAttribute), false) ? s.Replace(", ", " | ") : s;
    }
}
