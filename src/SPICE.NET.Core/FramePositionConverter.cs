using System.Text.Json.Serialization;

namespace SpiceNet.Core;

/// <summary>Ordered adjacent stages in the classical, geocentric position transformation.</summary>
public enum PositionFrame { J2000, Mod, Tod, Teme, Wgs84Ecef }

public sealed record FramePositionRequest([property: JsonRequired] PositionFrame From,
    [property: JsonRequired] PositionFrame To, [property: JsonRequired] TimeValue Epoch,
    [property: JsonRequired] Vector3d PositionKm)
{
    internal bool IsValid => Enum.IsDefined(From) && Enum.IsDefined(To) && From != To && Epoch is not null;
    internal bool Crosses(PositionFrame lower) => Math.Min((int)From, (int)To) <= (int)lower &&
        Math.Max((int)From, (int)To) > (int)lower;
    [JsonIgnore] public bool RequiresEop => Crosses(PositionFrame.Teme);
    [JsonIgnore] public bool RequiresNutation => Crosses(PositionFrame.Mod) || Crosses(PositionFrame.Tod);
    [JsonIgnore] public bool RequiresLsk => RequiresEop || Epoch?.Scale != TimeScale.Tt;
}

public sealed record FrameCoefficientPin(string Id, string Version, string Source, string Sha256,
    long FirstTtNanoseconds, long LastTtNanoseconds);

public sealed record FrameAssetSetPin(TimeKernelPin? Lsk, FrameCoefficientPin? Precession,
    FrameCoefficientPin? Nutation, EarthOrientationPin? Eop);

public sealed record FramePositionReplay([property: JsonRequired] FramePositionRequest Request,
    [property: JsonRequired] PrecessionReplay? Precession, [property: JsonRequired] NutationReplay? ModTod,
    [property: JsonRequired] NutationReplay? TodTeme, [property: JsonRequired] TemeTerrestrialReplay? Terrestrial,
    [property: JsonRequired] string AlgorithmVersion, [property: JsonRequired] string NumericRuntime,
    FrameAssetSetPin? AssetSet = null)
{
    public int SchemaVersion { get; init; } = 1;
    public string? ExpectedOutputSha256 { get; init; }

    public FramePositionResult Reproduce(LeapSecondsKernel? lsk, Nutation1980Table? nutation, EarthOrientationSeries? eop)
    {
        if (SchemaVersion is not (1 or 2) || (SchemaVersion == 1) != (ExpectedOutputSha256 is null) ||
            AlgorithmVersion != FramePositionConverter.AlgorithmVersion || NumericRuntime != PropagationReplay.CurrentRuntime)
            return new("ReplayMismatch");
        var fresh = FramePositionConverter.Transform(Request, lsk, nutation, eop);
        if (fresh.Error is not null) return fresh;
        var expected = fresh.Replay!;
        if (SchemaVersion == 1)
        {
            if (Precession is { SchemaVersion: not (1 or 2) } || ModTod is { SchemaVersion: not 1 } ||
                TodTeme is { SchemaVersion: not 1 } || Terrestrial is { SchemaVersion: not 1 })
                return new("ReplayMismatch");
            // Compare the same evidence fields the historical producer could record.
            expected = expected with
            {
                SchemaVersion = 1,
                ExpectedOutputSha256 = null,
                Precession = expected.Precession is { } p && Precession?.SchemaVersion is 1 or 2
                    ? p with { SchemaVersion = Precession.SchemaVersion, ExpectedOutputSha256 = null,
                        ExpectedPositionBits = Precession.SchemaVersion == 1 ? null : p.ExpectedPositionBits }
                    : expected.Precession,
                ModTod = LegacyNutation(expected.ModTod, ModTod),
                TodTeme = LegacyNutation(expected.TodTeme, TodTeme),
                Terrestrial = expected.Terrestrial is { } t && Terrestrial?.SchemaVersion == 1
                    ? t with { SchemaVersion = 1, ExpectedOutputSha256 = null } : expected.Terrestrial
            };
        }
        return expected == this ? fresh : new("ReplayMismatch");
    }

    private static NutationReplay? LegacyNutation(NutationReplay? fresh, NutationReplay? recorded) =>
        fresh is not null && recorded?.SchemaVersion == 1
            ? fresh with { SchemaVersion = 1, ExpectedOutputSha256 = null } : fresh;
}

public sealed class FramePositionResult
{
    public Vector3d? PositionKm { get; }
    public FramePositionReplay? Replay { get; }
    public string? Error { get; }
    public string? AssetDetail { get; }
    internal FramePositionResult(string error, string? assetDetail = null) => (Error, AssetDetail) = (error, assetDetail);
    internal FramePositionResult(Vector3d position, FramePositionReplay replay) => (PositionKm, Replay) = (position, replay);
}

public static class FramePositionConverter
{
    public const string AlgorithmVersion = "classical-geocentric-position-km/2";
    private static readonly FrameCoefficientPin PrecessionPin = new("IAU-1976", Precession1976.AlgorithmVersion,
        Precession1976.CoefficientSource, Precession1976.CoefficientSha256,
        -Precession1976.MaxAbsTtNanoseconds, Precession1976.MaxAbsTtNanoseconds);
    private static readonly FrameCoefficientPin NutationPin = new(Nutation1980Table.Id, Nutation1980Table.Version,
        Nutation1980Table.Source, Nutation1980Table.Sha256, -Precession1976.MaxAbsTtNanoseconds, Precession1976.MaxAbsTtNanoseconds);

    public static FramePositionResult Transform(FramePositionRequest? request, LeapSecondsKernel? lsk,
        Nutation1980Table? nutation, EarthOrientationSeries? eop)
    {
        if (request is null || !request.IsValid) return new("InvalidRoute");
        if (request.RequiresLsk && lsk is null) return new("MissingLsk");
        if (request.RequiresNutation && nutation is null) return new("MissingNutation");
        if (request.RequiresEop && eop is null) return new("MissingEop");
        var assets = new FrameAssetSetPin(request.RequiresLsk ? TimeKernelPin.Capture(lsk!) : null,
            request.Crosses(PositionFrame.J2000) ? PrecessionPin : null, request.RequiresNutation ? NutationPin : null,
            request.RequiresEop ? eop!.Pin : null);
        if (CheckCoverage(request, lsk, eop, assets) is { } failure) return failure;
        Vector3d position = request.PositionKm;
        PrecessionReplay? precession = null;
        NutationReplay? modTod = null, todTeme = null;
        TemeTerrestrialReplay? terrestrial = null;
        int step = Math.Sign((int)request.To - (int)request.From);
        // Each celestial stage uses the original epoch. A terrestrial stage needs the LSK even for TT input.
        LeapSecondsKernel? celestialLsk = request.Epoch.Scale == TimeScale.Tt ? null : lsk;
        for (int current = (int)request.From; current != (int)request.To; current += step)
        {
            var lower = (PositionFrame)Math.Min(current, current + step);
            if (lower == PositionFrame.J2000)
            {
                var direction = step > 0 ? PrecessionDirection.J2000ToMod : PrecessionDirection.ModToJ2000;
                var result = Precession1976.Transform(position, request.Epoch, direction, celestialLsk);
                if (!result.IsSuccess) return new("Precession/" + (result.TimeError?.ToString() ?? result.Error.ToString()));
                (position, precession) = (result.Position!.Value, result.Replay);
            }
            else if (lower == PositionFrame.Teme)
            {
                var direction = step > 0 ? TemeTerrestrialDirection.TemeToEarthFixed : TemeTerrestrialDirection.EarthFixedToTeme;
                var result = TemeTerrestrial.Transform(position, request.Epoch, direction, eop, lsk);
                if (!result.IsSuccess) return new("Terrestrial/" + (result.TimeError?.ToString() ?? result.Error.ToString()));
                (position, terrestrial) = (result.Position!.Value, result.Replay);
            }
            else
            {
                var direction = (lower, step) switch
                {
                    (PositionFrame.Mod, 1) => NutationDirection.ModToTod,
                    (PositionFrame.Mod, -1) => NutationDirection.TodToMod,
                    (PositionFrame.Tod, 1) => NutationDirection.TodToTeme,
                    _ => NutationDirection.TemeToTod
                };
                var result = Nutation1980.Transform(position, request.Epoch, direction, nutation, celestialLsk);
                if (!result.IsSuccess) return new("Nutation/" + (result.TimeError?.ToString() ?? result.Error.ToString()));
                position = result.Position!.Value;
                if (lower == PositionFrame.Mod) modTod = result.Replay;
                else todTeme = result.Replay;
            }
        }
        return new(position, new(request, precession, modTod, todTeme, terrestrial, AlgorithmVersion,
            PropagationReplay.CurrentRuntime, assets)
        {
            SchemaVersion = 2,
            ExpectedOutputSha256 = ReplayOutputHash.Position(position)
        });
    }

    private static FramePositionResult? CheckCoverage(FramePositionRequest request, LeapSecondsKernel? lsk,
        EarthOrientationSeries? eop, FrameAssetSetPin assets)
    {
        if (assets.Eop != null)
        {
            var utc = TimeConverter.Convert(request.Epoch, TimeScale.Utc, lsk);
            if (!utc.IsSuccess) return new("Terrestrial/" + utc.Error, utc.CoverageDetail);
            if (eop!.CheckSet(utc.Value!.Utc!, lsk!, out bool outside) is { } detail)
                return new(outside ? "Terrestrial/OutsideEopCoverage" : "Terrestrial/InconsistentAssetSet", detail);
        }
        var model = assets.Precession ?? assets.Nutation;
        if (model == null) return null;
        string stage = assets.Precession != null ? "Precession/" : "Nutation/";
        var tt = request.Epoch;
        if (tt.Scale != TimeScale.Tt)
        {
            var converted = TimeConverter.Convert(tt, TimeScale.Tt, lsk);
            if (!converted.IsSuccess) return new(stage + converted.Error, converted.CoverageDetail);
            tt = converted.Value!;
        }
        if (!tt.IsUniformCoordinate) return new(stage + "InvalidInput");
        if (Precession1976.Covers(tt)) return null;
        return new(stage + "OutsideModelRange", FormattableString.Invariant(
            $"{model.Id}/{model.Version} covers [{model.FirstTtNanoseconds}, {model.LastTtNanoseconds}] TT ns from J2000"));
    }
}
