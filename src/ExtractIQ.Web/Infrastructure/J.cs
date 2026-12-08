using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ExtractIQ.Web.Infrastructure;

/// <summary>Small helpers to read values from the page JSON sent by the browser.</summary>
public static class J
{
    public static string? Str(JsonNode? n)
    {
        if (n is null) return null;
        if (n is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return s;
            if (v.TryGetValue<JsonElement>(out var e))
            {
                return e.ValueKind switch
                {
                    JsonValueKind.String => e.GetString(),
                    JsonValueKind.Null => null,
                    JsonValueKind.Undefined => null,
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => e.GetRawText()
                };
            }
            return v.ToJsonString();
        }
        if (n is JsonArray a) return string.Join(" | ", a.Select(Str).Where(x => !string.IsNullOrEmpty(x)));
        return n.ToJsonString();
    }

    public static double? Num(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return double.IsFinite(d) ? d : null;
        if (v.TryGetValue<JsonElement>(out var e))
        {
            if (e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out d)) return double.IsFinite(d) ? d : null;
            if (e.ValueKind == JsonValueKind.String && double.TryParse(e.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
        }
        if (v.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
        return null;
    }

    public static int? Int(JsonNode? n)
    {
        var d = Num(n);
        return d is null ? null : (int)Math.Round(d.Value);
    }

    public static bool? Bool(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<bool>(out var b)) return b;
        if (v.TryGetValue<JsonElement>(out var e))
        {
            if (e.ValueKind == JsonValueKind.True) return true;
            if (e.ValueKind == JsonValueKind.False) return false;
        }
        var d = Num(n);
        return d is null ? null : d.Value != 0;
    }

    /// <summary>[x0, y0, x1, y1] as fractions of the sheet.</summary>
    public static double[]? Box(JsonNode? n)
    {
        if (n is not JsonArray a || a.Count < 4) return null;
        var r = new double[4];
        for (var i = 0; i < 4; i++)
        {
            var d = Num(a[i]);
            if (d is null) return null;
            r[i] = d.Value;
        }
        return r;
    }

    /// <summary>Only for short key columns (indexes). Full values are always kept in PageFields.Value.</summary>
    public static string? Cut(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];

    public static string? Clean(string? s)
    {
        if (s is null) return null;
        var t = s.Trim();
        return t.Length == 0 ? null : t;
    }

    public static string? Raw(JsonElement? e) =>
        e is { } x && x.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? x.GetRawText() : null;
}
