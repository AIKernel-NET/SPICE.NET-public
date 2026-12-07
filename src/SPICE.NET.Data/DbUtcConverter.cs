using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpiceNet.Data;

/// <summary>DB timestamps require an explicit UTC offset and fit the 100 ns grid without truncation.</summary>
public sealed class DbUtcConverter : JsonConverter<DateTimeOffset>
{
    private static readonly string[] Formats = ["yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"];

    public static bool TryParse(string? text, out DateTimeOffset value)
    {
        value = default;
        if (text is null) return false;
        int end;
        if (text.EndsWith('Z')) end = text.Length - 1;
        else if (text.EndsWith("+00:00", StringComparison.Ordinal)) end = text.Length - 6;
        else return false;
        if (end != 19 && (end < 21 || end > 27 || text[19] != '.')) return false;
        return DateTimeOffset.TryParseExact(text.AsSpan(0, end), Formats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
    }

    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String || !TryParse(reader.GetString(), out var value))
            throw new JsonException("Expected a UTC timestamp with Z or +00:00 and at most seven fractional digits.");
        return value;
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
    {
        if (value.Offset != TimeSpan.Zero) throw new JsonException("Expected UTC.");
        writer.WriteStringValue(value);
    }
}
