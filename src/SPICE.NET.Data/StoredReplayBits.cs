using System.Globalization;
using System.Text.Json.Serialization;
using SpiceNet.Core;

namespace SpiceNet.Data;

/// <summary>Exact IEEE 754 encodings, including the sign of zero, in an endian-independent wire format.</summary>
public sealed record StoredVectorBits([property: JsonRequired] string X,
    [property: JsonRequired] string Y, [property: JsonRequired] string Z)
{
    public static string Encode(double value) =>
        BitConverter.DoubleToUInt64Bits(value).ToString("X16", CultureInfo.InvariantCulture);

    public static StoredVectorBits Capture(Vector3d value) => new(Encode(value.X), Encode(value.Y), Encode(value.Z));
}

public sealed record StoredStateBits([property: JsonRequired] StoredVectorBits PositionKm,
    [property: JsonRequired] StoredVectorBits VelocityKmPerSecond)
{
    public static StoredStateBits Capture(CartesianState state) =>
        new(StoredVectorBits.Capture(state.PositionKm), StoredVectorBits.Capture(state.VelocityKmPerSecond));
}

public sealed record StoredDiagnosticsBits([property: JsonRequired] int Iterations,
    [property: JsonRequired] string EstimatedAnomalyErrorRad, [property: JsonRequired] string EstimatedPositionErrorKm,
    [property: JsonRequired] string EstimatedVelocityErrorKmPerSecond)
{
    public static StoredDiagnosticsBits Capture(PropagationDiagnostics diagnostics) =>
        new(diagnostics.Iterations, StoredVectorBits.Encode(diagnostics.EstimatedAnomalyErrorRad),
            StoredVectorBits.Encode(diagnostics.EstimatedPositionErrorKm),
            StoredVectorBits.Encode(diagnostics.EstimatedVelocityErrorKmPerSecond));
}

/// <summary>Content is the exact registered input bytes, serialized as Base64 by System.Text.Json.</summary>
public sealed record StoredReplayAsset<TPin>([property: JsonRequired] TPin Pin, [property: JsonRequired] byte[] Content);
