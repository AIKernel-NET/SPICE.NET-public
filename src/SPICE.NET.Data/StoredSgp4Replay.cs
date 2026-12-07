using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using SpiceNet.Core;

namespace SpiceNet.Data;

public sealed record StoredSgp4Replay(
    [property: JsonRequired] int SchemaVersion, [property: JsonRequired] TleAssetPin Tle,
    [property: JsonRequired] byte[] Content, [property: JsonRequired] double MinutesSinceEpoch,
    [property: JsonRequired] Sgp4GravityModel GravityModel, [property: JsonRequired] string NumericRuntime,
    [property: JsonRequired] Sgp4Provenance Provenance, [property: JsonRequired] StoredVectorBits PositionBits,
    [property: JsonRequired] StoredVectorBits VelocityBits)
{
    private static string Runtime =>
        $"{RuntimeInformation.FrameworkDescription}/{RuntimeInformation.RuntimeIdentifier}/{RuntimeInformation.ProcessArchitecture}";

    public static StoredSgp4Replay Capture(TleAsset asset, Sgp4GravityModel model, double minutes, Sgp4Result result) =>
        new(2, asset.AssetPin, asset.Snapshot(), minutes, model, Runtime, result.Provenance!,
            StoredVectorBits.Capture(result.State!.PositionKm), StoredVectorBits.Capture(result.State.VelocityKmPerSecond));

    public string? Reproduce(out Sgp4Result? result)
    {
        result = null;
        if (SchemaVersion != 2 || Tle is null || Content is null || Provenance is null ||
            PositionBits is null || VelocityBits is null || string.IsNullOrWhiteSpace(NumericRuntime)) return "InvalidRecord";
        if (NumericRuntime != Runtime) return "ReplayEnvironmentMismatch";
        if (TleAsset.Load(Tle, Content, out var snapshot) is { } loadError) return loadError;
        if (snapshot!.Evaluate(GravityModel, MinutesSinceEpoch, out var computed) is { } evaluationError)
            return evaluationError;
        if (computed!.Provenance != Provenance || StoredVectorBits.Capture(computed.State!.PositionKm) != PositionBits ||
            StoredVectorBits.Capture(computed.State.VelocityKmPerSecond) != VelocityBits) return "ReplayOutputMismatch";
        result = computed;
        return null;
    }
}
