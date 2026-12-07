using System.Text.Json;
using System.Text.Json.Serialization;
using SpiceNet.Core;

namespace SpiceNet.Data;

public sealed record DbHistoryRow(DateTimeOffset EpochUtc, CartesianState State);
public sealed record DbHistorySeries(int SchemaVersion, int TargetNaifId, int CenterNaifId, string Frame, DbHistoryRow[] Samples);

internal static class DbHistoryEvidence
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new DbUtcConverter(), new RequiredVectorConverter() }
    };

    // A history row represents three measured coordinates, including coordinates that happen to be zero.
    private sealed record Components(double X, double Y, double Z);
    private sealed class RequiredVectorConverter : JsonConverter<Vector3d>
    {
        public override Vector3d Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            var p = JsonSerializer.Deserialize<Components>(ref reader, options) ?? throw new JsonException();
            return new(p.X, p.Y, p.Z);
        }

        public override void Write(Utf8JsonWriter writer, Vector3d value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, new Components(value.X, value.Y, value.Z), options);
    }

    internal static DbHistorySeries? Read(byte[] bytes)
    {
        try { return JsonSerializer.Deserialize<DbHistorySeries>(bytes, Options); }
        catch (JsonException) { return null; }
    }

    internal static string Digest(HistorySummary h) => DbSetFormat.Hash("SPICE.NET/history-output/1", w =>
    {
        w.Write(h.Count);
        w.Write(h.MinRadiusKm); w.Write(h.MaxRadiusKm); w.Write(h.MeanRadiusKm); w.Write(h.ClosestSampleTdbSeconds);
        foreach (var e in h.Elements)
        {
            w.Write(e.EpochTdbSeconds);
            WriteVector(w, e.EccentricityVector);
            WriteVector(w, e.AngularMomentumKm2PerSecond);
            w.Write(e.ReciprocalSemiMajorAxisPerKm); w.Write(e.InclinationRad);
        }
    });

    private static void WriteVector(BinaryWriter writer, Vector3d vector)
    {
        writer.Write(vector.X); writer.Write(vector.Y); writer.Write(vector.Z);
    }

    internal static string Digest(DbSpkSeries series) => DbSetFormat.Hash("SPICE.NET/spk-series/1", w =>
    {
        var p = series.Provenance;
        w.Write((int)p.Options.Engine); w.Write((int)p.Options.Dispatch); w.Write((int)p.Options.FailurePolicy);
        w.Write(p.Options.ChunkSize); w.Write(p.Options.MaxDegreeOfParallelism); w.Write(p.LogicalChunkCount);
        w.Write(p.FallbackCount);
        if (p.Cspice is { } native)
        {
            w.Write(native.ToolkitVersion);
            w.Write(native.LibrarySha256);
        }
        w.Write(series.States.Length);
        foreach (var state in series.States)
        {
            WriteVector(w, state.PositionKm);
            WriteVector(w, state.VelocityKmPerSecond);
        }
    });
}
