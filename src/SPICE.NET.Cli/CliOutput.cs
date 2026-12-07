using System.Text.Json;

internal static class CliOutput
{
    internal static JsonSerializerOptions Json => WireJson.Options;

    internal static int Success(object envelope)
    {
        Console.WriteLine(JsonSerializer.Serialize(envelope, Json));
        return 0;
    }

    internal static int Fail(string command, string code)
    {
        return Failure(new { schemaVersion = 1, ok = false, command, error = code });
    }

    internal static int Failure(object envelope)
    {
        Console.WriteLine(JsonSerializer.Serialize(envelope, Json));
        return 2;
    }

    internal static int Fail(string command, string code, string? detail)
    {
        if (detail is null) return Fail(command, code);
        Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, ok = false, command, error = code, detail }, Json));
        return 2;
    }

    internal static async Task<T> ReadReplayAsync<T>(JsonSerializerOptions? options = null) where T : class
    {
        using var input = Console.OpenStandardInput();
        return await ReplayInput.Host().ReadAsync<T>(input, options ?? Json);
    }

    internal static async Task<T> ReadAsync<T>(JsonSerializerOptions? options = null) where T : class
    {
        const int maxBytes = 64 * 1024;
        byte[] data = new byte[maxBytes + 1];
        using var input = Console.OpenStandardInput();
        int size = await input.ReadAtLeastAsync(data, data.Length, throwOnEndOfStream: false);
        if (size > maxBytes) throw new JsonException("Request too large.");
        return JsonSerializer.Deserialize<T>(data.AsSpan(0, size), options ?? Json) ?? throw new JsonException();
    }
}
