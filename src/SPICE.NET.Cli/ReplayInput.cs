using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using SpiceNet.Data;

internal sealed class ReplayLimitException(string code) : Exception(code);

internal sealed record ReplayInput(int WireBytes, int AssetBytes)
{
    internal static ReplayInput Host() => new(
        Setting("SPICENET_MAX_REPLAY_BYTES", 128 * 1024 * 1024),
        Setting("SPICENET_MAX_REPLAY_ASSET_BYTES", (int)DbSetManager.DefaultMaxSetBytes));

    private static int Setting(string name, int fallback)
    {
        string? raw = Environment.GetEnvironmentVariable(name);
        if (raw is null) return fallback;
        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int value) &&
            value > 0 && value <= Array.MaxLength) return value;
        throw new ReplayLimitException("InvalidHostReplayPolicy");
    }

    internal async Task<T> ReadAsync<T>(Stream input, JsonSerializerOptions options) where T : class
    {
        // Bound the original bytes before parsing. Never reserve the host ceiling for a small archive.
        using var data = new MemoryStream();
        byte[] buffer = new byte[Math.Min(WireBytes, 16384)];
        int length = 0;
        while (true)
        {
            int count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, (long)WireBytes - length + 1)));
            if (count == 0) break;
            if (count > WireBytes - length) throw new ReplayLimitException("ReplayInputLimitExceeded");
            length += count;
            if (data.Capacity < length)
                data.Capacity = (int)Math.Min(WireBytes, Math.Max(length, 2L * data.Capacity));
            data.Write(buffer, 0, count);
        }
        return Decode<T>(data.GetBuffer().AsSpan(0, length), options);
    }

    private T Decode<T>(ReadOnlySpan<byte> json, JsonSerializerOptions options) where T : class
    {
        // The scan runs before System.Text.Json materializes arrays or archive-provided settings.
        var reader = new Utf8JsonReader(json);
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            if (reader.ValueTextEquals("maxAssetBytes"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out int advertised))
                    throw new JsonException();
                if (advertised > AssetBytes) throw new ReplayLimitException("ReplayAssetLimitExceeded");
            }
            else if (reader.ValueTextEquals("members"u8) || reader.ValueTextEquals("assets"u8) ||
                     reader.ValueTextEquals("payloads"u8))
            {
                // 'assets' is an object in frame records, an array of receipts in DB records.
                var items = reader;
                if (!items.Read() || items.TokenType != JsonTokenType.StartArray) continue;
                int count = 0;
                while (items.Read() && items.TokenType != JsonTokenType.EndArray)
                {
                    if (++count > DbSetManager.DefaultMaxMembers) throw new ReplayLimitException("ReplayMemberLimitExceeded");
                    items.Skip();
                }
            }
        }
        var bounded = new JsonSerializerOptions(options);
        bounded.Converters.Insert(0, new AssetConverter(AssetBytes));
        return JsonSerializer.Deserialize<T>(json, bounded) ?? throw new JsonException();
    }

    // One converter instance per input shares the decoded budget across every embedded asset.
    private sealed class AssetConverter(int remaining) : JsonConverter<byte[]>
    {
        public override byte[] Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String) throw new JsonException();
            ReadOnlySpan<byte> encoded = reader.ValueSpan;
            byte[]? scratch = null;
            try
            {
                if (reader.ValueIsEscaped)
                {
                    scratch = ArrayPool<byte>.Shared.Rent(encoded.Length);
                    encoded = scratch.AsSpan(0, reader.CopyString(scratch));
                }
                if (!Base64.IsValid(encoded, out int length)) throw new JsonException();
                if (length > remaining) throw new ReplayLimitException("ReplayAssetLimitExceeded");
                remaining -= length;
                byte[] bytes = new byte[length];
                if (Base64.DecodeFromUtf8(encoded, bytes, out _, out int written) != OperationStatus.Done || written != length)
                    throw new JsonException();
                return bytes;
            }
            finally { if (scratch != null) ArrayPool<byte>.Shared.Return(scratch, clearArray: true); }
        }

        public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options) =>
            writer.WriteBase64StringValue(value);
    }
}
