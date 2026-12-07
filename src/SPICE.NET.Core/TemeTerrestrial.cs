using System.Text.Json.Serialization;

namespace SpiceNet.Core;

public enum TemeTerrestrialDirection { TemeToEarthFixed, EarthFixedToTeme }
public enum TemeTerrestrialError { InvalidInput, MissingEop, OutsideEopCoverage, EpochConversionFailed, NumericalRange, ReplayMismatch, InconsistentAssetSet }

public sealed record TemeTerrestrialReplay([property: JsonRequired] double X, [property: JsonRequired] double Y,
    [property: JsonRequired] double Z, [property: JsonRequired] TemeTerrestrialDirection Direction,
    [property: JsonRequired] TimeValue Epoch, [property: JsonRequired] EarthOrientationPin Eop,
    [property: JsonRequired] TimeKernelPin Lsk, [property: JsonRequired] string AlgorithmVersion,
    [property: JsonRequired] string TimeAlgorithmVersion, [property: JsonRequired] string NumericRuntime)
{
    public int SchemaVersion { get; init; } = 1;
    public string? ExpectedOutputSha256 { get; init; }

    public TemeTerrestrialResult Reproduce(EarthOrientationSeries? eop, LeapSecondsKernel? lsk)
    {
        if (SchemaVersion is not (1 or 2) || (SchemaVersion == 1) != (ExpectedOutputSha256 is null) ||
            AlgorithmVersion != TemeTerrestrial.AlgorithmVersion || TimeAlgorithmVersion != TimeConverter.AlgorithmVersion ||
            NumericRuntime != PropagationReplay.CurrentRuntime || eop is null || Eop != eop.Pin ||
            lsk is null || Lsk != TimeKernelPin.Capture(lsk))
            return new(TemeTerrestrialError.ReplayMismatch);
        var result = TemeTerrestrial.Transform(new(X, Y, Z), Epoch, Direction, eop, lsk);
        if (result.Replay is { } replay && SchemaVersion == 2 && replay.ExpectedOutputSha256 != ExpectedOutputSha256)
            return new(TemeTerrestrialError.ReplayMismatch);
        return result;
    }
}

public sealed class TemeTerrestrialResult
{
    public bool IsSuccess => Error is null;
    public TemeTerrestrialError? Error { get; }
    public TimeConversionError? TimeError { get; }
    public string? AssetDetail { get; }
    public Vector3d? Position { get; }
    public double? GmstRadians { get; }
    public EarthOrientationValues? EarthOrientation { get; }
    public TemeTerrestrialReplay? Replay { get; }
    internal TemeTerrestrialResult(TemeTerrestrialError error, TimeConversionError? cause = null, string? detail = null) =>
        (Error, TimeError, AssetDetail) = (error, cause, detail);
    internal TemeTerrestrialResult(Vector3d position, double angle, EarthOrientationValues values, TemeTerrestrialReplay replay)
        => (Position, GmstRadians, EarthOrientation, Replay) = (position, angle, values, replay);
}

/// <summary>Geocentric TEME-of-date position and conventional ITRS-aligned terrestrial position, in unchanged units.</summary>
public static class TemeTerrestrial
{
    public const string AlgorithmVersion = "vallado-teme-gmst82-pm80-finals2000a-observed-linear/2";
    private static readonly int J2000Day = new DateOnly(2000, 1, 1).DayNumber;

    public static TemeTerrestrialResult Transform(Vector3d position, TimeValue? epoch, TemeTerrestrialDirection direction,
        EarthOrientationSeries? eop, LeapSecondsKernel? lsk)
    {
        if (!Enum.IsDefined(direction) || epoch is null || !Finite(position)) return new(TemeTerrestrialError.InvalidInput);
        if (eop is null) return new(TemeTerrestrialError.MissingEop);
        var conversion = TimeConverter.Convert(epoch, TimeScale.Utc, lsk);
        if (!conversion.IsSuccess) return new(TemeTerrestrialError.EpochConversionFailed, conversion.Error, conversion.CoverageDetail);
        var utc = conversion.Value!.Utc!;
        if (eop.CheckSet(utc, lsk!, out bool outside) is { } detail)
            return new(outside ? TemeTerrestrialError.OutsideEopCoverage : TemeTerrestrialError.InconsistentAssetSet,
                detail: detail);
        if (!lsk!.TryGetDeltaAtEndOfDay(utc.Date, out int leap))
            return new(TemeTerrestrialError.EpochConversionFailed, TimeConversionError.OutsideCoverage);
        double elapsed = utc.Hour * 3600 + utc.Minute * 60 + utc.Second + utc.Nanosecond * 1e-9 + utc.PicosecondRemainder * 1e-12;
        if (!eop.TryInterpolate(utc.Date, elapsed, leap, out var sample)) return new(TemeTerrestrialError.OutsideEopCoverage);
        double ut1Seconds = elapsed + sample.Ut1MinusUtcSeconds;
        double t = ((utc.Date.DayNumber - J2000Day - 0.5) + ut1Seconds / 86_400) / 36_525;
        // Drop complete sidereal turns algebraically before evaluating sin/cos.
        double sidereal = 24_110.54841 + ut1Seconds + t * (8_640_184.812866 + t * (0.093104 - 0.0000062 * t));
        double reduced = sidereal % 86_400;
        if (reduced < 0) reduced += 86_400;
        double theta = reduced * (Math.Tau / 86_400);

        double xp = sample.XpArcseconds * (Math.PI / 648_000);
        double yp = sample.YpArcseconds * (Math.PI / 648_000);
        var result = direction == TemeTerrestrialDirection.TemeToEarthFixed
            ? RotateY(RotateX(RotateZ(position, -theta), yp), xp)
            : RotateZ(RotateX(RotateY(position, -xp), -yp), theta);
        if (!Finite(result)) return new(TemeTerrestrialError.NumericalRange);
        var replay = new TemeTerrestrialReplay(position.X, position.Y, position.Z, direction, epoch, eop.Pin,
            TimeKernelPin.Capture(lsk), AlgorithmVersion, TimeConverter.AlgorithmVersion, PropagationReplay.CurrentRuntime)
        {
            SchemaVersion = 2,
            ExpectedOutputSha256 = ReplayOutputHash.Position(result)
        };
        return new(result, theta, sample, replay);
    }

    private static bool Finite(Vector3d v) => double.IsFinite(v.X) && double.IsFinite(v.Y) && double.IsFinite(v.Z);
    private static Vector3d RotateX(Vector3d v, double a)
    {
        var (s, c) = Math.SinCos(a);
        return new(v.X, c * v.Y - s * v.Z, s * v.Y + c * v.Z);
    }
    private static Vector3d RotateY(Vector3d v, double a)
    {
        var (s, c) = Math.SinCos(a);
        return new(c * v.X + s * v.Z, v.Y, -s * v.X + c * v.Z);
    }
    private static Vector3d RotateZ(Vector3d v, double a)
    {
        var (s, c) = Math.SinCos(a);
        return new(c * v.X - s * v.Y, s * v.X + c * v.Y, v.Z);
    }
}
