using System.Text.Json.Serialization;
using SpiceNet.Core;

namespace SpiceNet.Data;

public enum StoredReplayStatus
{
    Success,
    InvalidRecord,
    AssetUnavailable,
    AssetMismatch,
    PropagationFailed,
    OutputMismatch
}

public sealed record StoredGravityPin(
    [property: JsonRequired] string Id,
    [property: JsonRequired] string Version,
    [property: JsonRequired] string Source,
    [property: JsonRequired] string Sha256,
    [property: JsonRequired] double ValidFromTdbSeconds,
    [property: JsonRequired] double ValidThroughTdbSeconds,
    [property: JsonRequired] double Km3PerSecond2)
{
    internal bool Matches(GravityAsset asset) =>
        Id == asset.Id && Version == asset.Version && Source == asset.Source.OriginalString &&
        string.Equals(Sha256, asset.Sha256, StringComparison.OrdinalIgnoreCase) &&
        SameBits(ValidFromTdbSeconds, asset.ValidFromTdbSeconds) &&
        SameBits(ValidThroughTdbSeconds, asset.ValidThroughTdbSeconds) &&
        SameBits(Km3PerSecond2, asset.Km3PerSecond2);

    private static bool SameBits(double a, double b) =>
        BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b);
}

/// <summary>
/// JSON-compatible versioned record of the inputs for one CPU elliptical two-body evaluation.
/// Every field is required on the wire, including numerical inputs whose legal range includes zero.
/// </summary>
public sealed record StoredPropagationReplay(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] string AlgorithmVersion,
    [property: JsonRequired] string NumericRuntime,
    [property: JsonRequired] double SemiMajorAxisKm,
    [property: JsonRequired] double Eccentricity,
    [property: JsonRequired] double InclinationRad,
    [property: JsonRequired] double AscendingNodeRad,
    [property: JsonRequired] double ArgumentOfPeriapsisRad,
    [property: JsonRequired] double MeanAnomalyRad,
    [property: JsonRequired] double EpochTdbSeconds,
    [property: JsonRequired] double TargetTdbSeconds,
    [property: JsonRequired] double AnomalyToleranceRad,
    [property: JsonRequired] int MaxIterations,
    [property: JsonRequired] double? MaxEstimatedPositionErrorKm,
    [property: JsonRequired] double? MaxEstimatedVelocityErrorKmPerSecond,
    [property: JsonRequired] StoredGravityPin Gravity,
    byte[]? GravityContent = null,
    StoredStateBits? ExpectedState = null,
    StoredDiagnosticsBits? ExpectedDiagnostics = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CspiceIdentity? Cspice { get; init; }

    /// <summary>Captures embedded gravity and bit-exact witnesses; schema 3 also pins the native engine.</summary>
    public static StoredPropagationReplay Capture(PropagationResult result, ReadOnlySpan<byte> gravityContent)
    {
        if (result?.Replay is null || result.State is null || result.Diagnostics is null)
            throw new ArgumentException("A successful propagation is required.", nameof(result));
        var saved = CaptureInputs(result.Replay);
        var g = result.Replay.Gravity;
        byte[] snapshot = gravityContent.ToArray();
        if (GravityAsset.Load(g.Id, g.Version, g.Source, g.Sha256, g.ValidFromTdbSeconds,
            g.ValidThroughTdbSeconds, snapshot, out _) != GravityAssetStatus.Success)
            throw new ArgumentException("The content must match the original gravity asset.", nameof(gravityContent));
        return saved with { SchemaVersion = result.Replay.Cspice is null ? 2 : 3, Cspice = result.Replay.Cspice,
            GravityContent = snapshot, ExpectedState = StoredStateBits.Capture(result.State),
            ExpectedDiagnostics = StoredDiagnosticsBits.Capture(result.Diagnostics) };
    }

    /// <summary>Legacy schema 1. Requires an independent catalog and has no original output witness.</summary>
    public static StoredPropagationReplay Capture(PropagationReplay replay)
    {
        ArgumentNullException.ThrowIfNull(replay);
        if (replay.Cspice is not null)
            throw new ArgumentException("A CSPICE archive requires the successful result and gravity bytes.", nameof(replay));
        return CaptureInputs(replay);
    }

    private static StoredPropagationReplay CaptureInputs(PropagationReplay replay)
    {
        var g = replay.Gravity;
        var pin = new StoredGravityPin(g.Id, g.Version, g.Source.OriginalString, g.Sha256,
            g.ValidFromTdbSeconds, g.ValidThroughTdbSeconds, g.Km3PerSecond2);
        var e = replay.Elements;
        return new StoredPropagationReplay(1, replay.AlgorithmVersion, replay.NumericRuntime,
            e.SemiMajorAxisKm, e.Eccentricity, e.InclinationRad, e.AscendingNodeRad, e.ArgumentOfPeriapsisRad,
            e.MeanAnomalyRad, e.EpochTdbSeconds, replay.TargetTdbSeconds, replay.Settings.AnomalyToleranceRad,
            replay.Settings.MaxIterations, replay.Settings.MaxEstimatedPositionErrorKm,
            replay.Settings.MaxEstimatedVelocityErrorKmPerSecond, pin);
    }

    public StoredReplayStatus Reproduce(out PropagationResult? result) => ReproduceStandalone(null, out result);

    public StoredReplayStatus ReproduceWithCspice(ICspiceOrbitProvider? provider, out PropagationResult? result) =>
        ReproduceStandalone(provider, out result);

    private StoredReplayStatus ReproduceStandalone(ICspiceOrbitProvider? provider, out PropagationResult? result)
    {
        result = null;
        if (SchemaVersion is not (2 or 3) || !ValidEngine || GravityContent is null || ExpectedState is null || ExpectedDiagnostics is null ||
            string.IsNullOrWhiteSpace(AlgorithmVersion) || string.IsNullOrWhiteSpace(NumericRuntime) ||
            Gravity is null || string.IsNullOrWhiteSpace(Gravity.Id) || string.IsNullOrWhiteSpace(Gravity.Version) ||
            !Uri.TryCreate(Gravity.Source, UriKind.Absolute, out var source))
            return StoredReplayStatus.InvalidRecord;
        var loaded = GravityAsset.Load(Gravity.Id, Gravity.Version, source, Gravity.Sha256,
            Gravity.ValidFromTdbSeconds, Gravity.ValidThroughTdbSeconds, GravityContent, out var asset);
        if (loaded != GravityAssetStatus.Success || !Gravity.Matches(asset!)) return StoredReplayStatus.AssetMismatch;
        if (!asset!.Covers(EpochTdbSeconds)) return StoredReplayStatus.AssetUnavailable;
        return Evaluate(asset!, provider, out result);
    }

    public StoredReplayStatus Reproduce(GravityAssetCatalog catalog, out PropagationResult? result) =>
        Reproduce(catalog, null, out result);

    public StoredReplayStatus Reproduce(GravityAssetCatalog catalog, ICspiceOrbitProvider? cspice, out PropagationResult? result)
    {
        result = null;
        if (SchemaVersion is not (1 or 2 or 3) || !ValidEngine ||
            SchemaVersion >= 2 && (GravityContent is null || ExpectedState is null || ExpectedDiagnostics is null) ||
            SchemaVersion == 1 && (GravityContent is not null || ExpectedState is not null || ExpectedDiagnostics is not null) ||
            string.IsNullOrWhiteSpace(AlgorithmVersion) || string.IsNullOrWhiteSpace(NumericRuntime) ||
            catalog is null || Gravity is null || string.IsNullOrWhiteSpace(Gravity.Id) || string.IsNullOrWhiteSpace(Gravity.Version))
            return StoredReplayStatus.InvalidRecord;

        var lookup = catalog.Resolve(Gravity.Id, Gravity.Version, EpochTdbSeconds, out var asset);
        if (lookup != GravityAssetStatus.Success) return StoredReplayStatus.AssetUnavailable;
        if (!Gravity.Matches(asset!)) return StoredReplayStatus.AssetMismatch;
        if (SchemaVersion >= 2) return ReproduceStandalone(cspice, out result);

        return Evaluate(asset!, cspice, out result);
    }

    private bool ValidEngine => SchemaVersion == 3
        ? Cspice is { IsValid: true } && AlgorithmVersion == TwoBodyBatch.CspiceAlgorithmVersion
        : Cspice is null && AlgorithmVersion != TwoBodyBatch.CspiceAlgorithmVersion;

    private StoredReplayStatus Evaluate(GravityAsset asset, ICspiceOrbitProvider? provider, out PropagationResult? result)
    {
        var elements = new EllipticElements(SemiMajorAxisKm, Eccentricity, InclinationRad, AscendingNodeRad,
            ArgumentOfPeriapsisRad, MeanAnomalyRad, EpochTdbSeconds);
        var settings = new SolverSettings(AnomalyToleranceRad, MaxIterations, MaxEstimatedPositionErrorKm,
            MaxEstimatedVelocityErrorKmPerSecond);
        var replay = new PropagationReplay(elements, TargetTdbSeconds, asset, settings, AlgorithmVersion, NumericRuntime) { Cspice = Cspice };
        result = replay.Reproduce(provider);
        if (!result.IsSuccess) return StoredReplayStatus.PropagationFailed;
        if (SchemaVersion >= 2 && (ExpectedState != StoredStateBits.Capture(result.State!) ||
            ExpectedDiagnostics != StoredDiagnosticsBits.Capture(result.Diagnostics!)))
        {
            result = null;
            return StoredReplayStatus.OutputMismatch;
        }
        return StoredReplayStatus.Success;
    }
}
