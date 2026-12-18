using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RepoVouch.Core.Contracts;

/// <summary>JSON conventions of SM 1.1 and 1.3: camelCase, snake_case enums, UTC second-precision timestamps.</summary>
public static class RepoVouchJson
{
    public static readonly JsonSerializerOptions Options = Create();

    /// <summary>Compact options for persisted JSON columns (same conventions).</summary>
    public static JsonSerializerOptions Create()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Apply(o);
        return o;
    }

    public static void Apply(JsonSerializerOptions o)
    {
        o.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        // Responses are application/json, never embedded in HTML; clients render all text as plain text (api-web.md 8.3).
        // The relaxed encoder keeps quotes and non-ASCII readable while still escaping control characters.
        o.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
        o.PropertyNameCaseInsensitive = true;
        o.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
        o.UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip;
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false));
        o.Converters.Add(new UtcTimestampConverter());
        o.Converters.Add(new NullableUtcTimestampConverter());
    }

    public static string FormatTimestamp(DateTime value) =>
        DateTime.SpecifyKind(value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value, DateTimeKind.Utc)
            .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static bool TryParseTimestamp(string? s, out DateTime value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
            return false;
        value = dto.UtcDateTime;
        return true;
    }

    private sealed class UtcTimestampConverter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String || !TryParseTimestamp(reader.GetString(), out var v))
                throw new JsonException("Expected an RFC 3339 timestamp.");
            return v;
        }

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
            writer.WriteStringValue(FormatTimestamp(value));
    }

    private sealed class NullableUtcTimestampConverter : JsonConverter<DateTime?>
    {
        public override bool HandleNull => true;

        public override DateTime? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null) return null;
            if (reader.TokenType != JsonTokenType.String || !TryParseTimestamp(reader.GetString(), out var v))
                throw new JsonException("Expected an RFC 3339 timestamp or null.");
            return v;
        }

        public override void Write(Utf8JsonWriter writer, DateTime? value, JsonSerializerOptions options)
        {
            if (value is null) writer.WriteNullValue();
            else writer.WriteStringValue(FormatTimestamp(value.Value));
        }
    }
}
