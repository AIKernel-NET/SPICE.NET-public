using System.Buffers;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIKernel.Abstractions.Capabilities;
using AIKernel.Dtos.Capabilities;
using SpiceNet.Core;
using SpiceNet.Data;

namespace SpiceNet.Capability;

/// <summary>Adapts mounted AIKernel calls to the same calculation and Replay paths as the SDK.</summary>
public sealed class SpiceInvoker : ICapabilityModuleInvoker
{
    private sealed record PointInput(CoordinatePoint Point, CoordinateRepresentation Target);
    private sealed record DatabaseInput<T>(string Id, string Version, string SetSha256, DateTimeOffset TargetUtc, T Query);
    private sealed record TextInput(string Id, string Version, string SetSha256, DateTimeOffset TargetUtc,
        TextKernelSelection Selection, TextKernelQuery Query);
    private sealed record Outcome(object? Value = null, object? Replay = null, string? Error = null);
    private sealed class InvalidInputException : Exception;
    internal delegate Task<DbSetResult> DatabaseReader(string root, string id, string version, string sha,
        DateTimeOffset utc, CancellationToken token);
    private readonly DatabaseReader readDatabase;
    private static readonly JsonSerializerOptions Json = new(WireJson.Options)
    {
        AllowOutOfOrderMetadataProperties = true,
        Converters = { new DbUtcConverter() }
    };

    public SpiceInvoker() : this(ReadRegisteredSet) { }
    internal SpiceInvoker(DatabaseReader readDatabase) => this.readDatabase = readDatabase;

    public async ValueTask<CapabilityInvocationResult> InvokeAsync(CapabilityInvocationRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (request?.CapabilityId != "spice.net" || request.Arguments is not { Count: 1 } ||
                !request.Arguments.TryGetValue("request", out var json) || json is null)
                return Failure(request, "InvalidArguments");
            if (json.Length > 64 * 1024 || Encoding.UTF8.GetByteCount(json) > 64 * 1024)
                return Failure(request, "RequestTooLarge");
            Outcome outcome = request.Operation switch
            {
                "spice.coordinates" => Coordinates(Read<PointInput>(json)),
                "spice.window" => Window(Read<WindowRequest>(json)),
                "spice.time" => await Calculate(Read<DatabaseInput<DbTimeRequest>>(json), q => new(Time: q), cancellationToken),
                "spice.frame" => await Calculate(Read<DatabaseInput<DbFrameRequest>>(json), q => new(Frame: q), cancellationToken),
                "spice.spk" => await Calculate(Read<DatabaseInput<DbSpkRequest>>(json), q => new(Spk: q), cancellationToken),
                "spice.pck" or "spice.sclk" => await Text(Read<TextInput>(json), request.Operation, cancellationToken),
                _ => new(Error: "UnsupportedOperation")
            };
            cancellationToken.ThrowIfCancellationRequested();
            if (outcome.Error != null) return Failure(request, outcome.Error);
            if (outcome.Replay is null) return Failure(request, "InternalError");
            return Success(request, outcome.Value, outcome.Replay);
        }
        catch (InvalidInputException) { return Failure(request, "InvalidArguments"); }
        catch (Exception error) when (error is not OperationCanceledException) { return Failure(request, "InternalError"); }
    }

    private static CapabilityInvocationResult Failure(CapabilityInvocationRequest? request, string code) =>
        new(request?.InvocationId ?? "", request?.CapabilityId ?? "", false, null, code, null, null,
            ImmutableDictionary<string, string>.Empty);

    private static CapabilityInvocationResult Success(CapabilityInvocationRequest request, object? value, object replay)
    {
        var buffer = new ArrayBufferWriter<byte>();
        string replayHash;
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", 1);
            writer.WritePropertyName("result");
            JsonSerializer.Serialize(writer, value, Json);
            writer.WritePropertyName("replay");
            writer.Flush();
            int replayStart = buffer.WrittenCount;
            JsonSerializer.Serialize(writer, replay, Json);
            writer.Flush();
            replayHash = Hash(buffer.WrittenSpan[replayStart..]);
            writer.WriteEndObject();
            writer.Flush();
        }
        return new(request.InvocationId, request.CapabilityId, true, Hash(buffer.WrittenSpan), null, null, replayHash,
            new Dictionary<string, string> { ["response"] = Encoding.UTF8.GetString(buffer.WrittenSpan) });
    }

    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static T Read<T>(string json) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(json, Json) ?? throw new InvalidInputException(); }
        catch (Exception error) when (error is JsonException or NotSupportedException) { throw new InvalidInputException(); }
    }

    private static Outcome Coordinates(PointInput input)
    {
        var result = PointCoordinates.Convert(input.Point, input.Target);
        return new(result.Point, result.Replay, result.Error?.ToString());
    }

    private static Outcome Window(WindowRequest input)
    {
        var result = TimeWindows.Evaluate(input);
        return new(new { result.Intervals, result.Included }, result.Replay, result.Error?.ToString());
    }

    private static Task<DbSetResult> ReadRegisteredSet(string root, string id, string version, string sha,
        DateTimeOffset utc, CancellationToken token)
    {
        if (!File.GetAttributes(Path.Combine(root, "sets")).HasFlag(FileAttributes.Directory))
            return Task.FromResult(new DbSetResult("DatabaseUnavailable"));
        return new DbSetManager(root, (int)DbSetManager.DefaultMaxSetBytes).LoadAsync(id, version, sha, utc, token);
    }

    private async Task<DbSetResult> Load(string id, string version, string sha, DateTimeOffset utc, CancellationToken token)
    {
        string? root = Environment.GetEnvironmentVariable("SPICENET_DB_ROOT");
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)) return new("DatabaseNotConfigured");
        try
        {
            var db = await readDatabase(root, id, version, sha, utc, token);
            // The SDK supplies member detail for asset failures; registry I/O failures have no member.
            return db is { Error: "StorageUnavailable", Detail: null } ? new("DatabaseUnavailable") : db;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return new("DatabaseUnavailable"); }
    }

    private async Task<Outcome> Calculate<T>(DatabaseInput<T> input, Func<T, DbCalculation> create,
        CancellationToken token) where T : class
    {
        if (input.Query is null) return new(Error: "InvalidArguments");
        var query = create(input.Query);
        if (DbCalculator.CheckSpkRequest(query) is { Error: { } error }) return new(Error: error);
        var db = await Load(input.Id, input.Version, input.SetSha256, input.TargetUtc, token);
        if (db.Error != null) return new(Error: db.Error);
        var result = DbCalculator.Calculate(db.Replay!, query);
        return new(result.Output, result.Replay, result.Error);
    }

    private async Task<Outcome> Text(TextInput input, string operation, CancellationToken token)
    {
        bool clock = input.Query.Operation is >= TextKernelOperation.EncodeClock and <= TextKernelOperation.EtToClock;
        if (!input.Query.HasValidShape() || clock != (operation == "spice.sclk") ||
            input.Query.Operation == TextKernelOperation.Variable) return new(Error: "InvalidQuery");
        var db = await Load(input.Id, input.Version, input.SetSha256, input.TargetUtc, token);
        if (db.Error != null) return new(Error: db.Error);
        var result = TextKernelCalculation.Evaluate(db.Replay!, input.Selection, input.Query);
        return new(result.Value, result.Replay, result.Error);
    }
}
