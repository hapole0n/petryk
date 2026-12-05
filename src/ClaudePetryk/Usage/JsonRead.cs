using System.Globalization;
using System.Text.Json;

namespace ClaudePetryk.Usage;

/// <summary>Type-strict JsonElement helpers: a missing property or a wrong type reads as null, nothing throws.</summary>
internal static class JsonRead
{
    public static JsonElement Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    public static string? Str(JsonElement e, string name)
    {
        if (Prop(e, name) is not { ValueKind: JsonValueKind.String } v)
            return null;
        try
        {
            return v.GetString();
        }
        catch (InvalidOperationException) // invalid UTF-8 inside the string: JsonDocument.Parse lets it through
        {
            return null;
        }
    }

    public static double? Number(JsonElement e, string name) =>
        Prop(e, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;

    public static DateTimeOffset? IsoDate(JsonElement e, string name) =>
        DateTimeOffset.TryParse(Str(e, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)
            ? d.ToUniversalTime()
            : null;
}
