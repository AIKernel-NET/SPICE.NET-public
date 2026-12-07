using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace SpiceNet.Core;

public enum PrecessionDirection { J2000ToMod, ModToJ2000 }
public enum PrecessionError { InvalidInput, EpochConversionFailed, OutsideModelRange, NumericalRange, ReplayMismatch }

/// <summary>A position in unchanged length units, or a direction in unchanged dimensionless units.</summary>
public sealed class PrecessionResult
{
    public Vector3d? Position { get; }
    public PrecessionReplay? Replay { get; }
    public PrecessionError? Error { get; }
    public TimeConversionError? TimeError { get; }
    public bool IsSuccess => Error is null;

    internal PrecessionResult(Vector3d value, PrecessionReplay replay) => (Position, Replay) = (value, replay);
    internal PrecessionResult(PrecessionError error, TimeConversionError? cause = null) => (Error, TimeError) = (error, cause);
}

public sealed record PrecessionReplay([property: JsonRequired] double X, [property: JsonRequired] double Y,
    [property: JsonRequired] double Z, [property: JsonRequired] PrecessionDirection Direction,
    [property: JsonRequired] TimeValue Epoch, [property: JsonRequired] long TtNanoseconds,
    [property: JsonRequired] TimeKernelPin? TimeKernel,
    [property: JsonRequired] string AlgorithmVersion, [property: JsonRequired] string TimeAlgorithmVersion,
    [property: JsonRequired] string CoefficientSource, [property: JsonRequired] string CoefficientSha256,
    [property: JsonRequired] string NumericRuntime, int TtPicosecondRemainder = 0,
    int SchemaVersion = 1, string? ExpectedPositionBits = null)
{
    public string? ExpectedOutputSha256 { get; init; }

    public PrecessionResult Reproduce(LeapSecondsKernel? kernel = null)
    {
        if (SchemaVersion is not (1 or 2 or 3) || (SchemaVersion == 1) != (ExpectedPositionBits is null) ||
            (SchemaVersion == 3) != (ExpectedOutputSha256 is not null) ||
            NumericRuntime != PropagationReplay.CurrentRuntime || AlgorithmVersion != Precession1976.AlgorithmVersion ||
            !(TimeAlgorithmVersion == TimeConverter.AlgorithmVersion || SchemaVersion == 1 &&
              TimeConverter.IsLegacyDirectTt(TimeAlgorithmVersion, Epoch, TimeKernel, TtPicosecondRemainder)) ||
            CoefficientSource != Precession1976.CoefficientSource ||
            CoefficientSha256 != Precession1976.CoefficientSha256 || (TimeKernel is null) != (kernel is null) ||
            (kernel is not null && TimeKernel != TimeKernelPin.Capture(kernel)))
            return new(PrecessionError.ReplayMismatch);
        var result = Precession1976.Transform(new(X, Y, Z), Epoch, Direction, kernel);
        return result.IsSuccess && (result.Replay!.TtNanoseconds != TtNanoseconds ||
            result.Replay.TtPicosecondRemainder != TtPicosecondRemainder ||
            SchemaVersion >= 2 && result.Replay.ExpectedPositionBits != ExpectedPositionBits ||
            SchemaVersion == 3 && result.Replay.ExpectedOutputSha256 != ExpectedOutputSha256)
            ? new(PrecessionError.ReplayMismatch) : result;
    }
}

/// <summary>Classical FK5 precession of position vectors between mean J2000 axes and mean axes of date.</summary>
public static class Precession1976
{
    public const string AlgorithmVersion = "iau1976-fk5-position/1";
    public const string CoefficientSource = "https://ntrs.nasa.gov/citations/19790047451";
    internal const long CenturyNanoseconds = 3_155_760_000_000_000_000;
    public const long MaxAbsTtNanoseconds = 1_262_304_000_000_000_000;

    internal static bool Covers(TimeValue tt) =>
        Int128.Abs(tt.UniformPicoseconds) <= (Int128)MaxAbsTtNanoseconds * 1000;

    internal static double JulianCenturies(TimeValue tt) =>
        (tt.Nanoseconds!.Value + tt.PicosecondRemainder * 0.001) / CenturyNanoseconds;

    private readonly record struct Cubic(double Linear, double Quadratic, double Third)
    {
        public double Radians(double t) => (t * (Linear + t * (Quadratic + t * Third))) * (Math.PI / 648_000);
        public string Coefficients => FormattableString.Invariant($"{Linear:R},{Quadratic:R},{Third:R}");
    }

    private static readonly Cubic Zeta = new(2306.2181, 0.30188, 0.017998);
    private static readonly Cubic Theta = new(2004.3109, -0.42665, -0.041833);
    private static readonly Cubic Z = new(2306.2181, 1.09468, 0.018203);
    public static string CoefficientSha256 { get; } = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(
        $"IAU1976 arcsec/Julian-century\nzeta={Zeta.Coefficients}\ntheta={Theta.Coefficients}\nz={Z.Coefficients}\n")));

    public static PrecessionResult Transform(Vector3d position, TimeValue? epoch, PrecessionDirection direction,
        LeapSecondsKernel? kernel = null)
    {
        if (epoch is null || !Enum.IsDefined(direction) || !Finite(position))
            return new(PrecessionError.InvalidInput);
        TimeValue tt;
        if (kernel is null && epoch.Scale == TimeScale.Tt)
        {
            if (!epoch.IsUniformCoordinate) return new(PrecessionError.InvalidInput);
            tt = epoch;
        }
        else
        {
            var result = TimeConverter.Convert(epoch, TimeScale.Tt, kernel);
            if (!result.IsSuccess) return new(PrecessionError.EpochConversionFailed, result.Error);
            tt = result.Value!;
        }
        if (!Covers(tt)) return new(PrecessionError.OutsideModelRange);

        double centuries = JulianCenturies(tt);
        double zeta = Zeta.Radians(centuries), theta = Theta.Radians(centuries), z = Z.Radians(centuries);
        // Active, right-handed rotations on column vectors; apply the inverse in reverse order.
        var output = direction == PrecessionDirection.J2000ToMod
            ? AroundZ(AroundY(AroundZ(position, zeta), -theta), z)
            : AroundZ(AroundY(AroundZ(position, -z), theta), -zeta);
        if (!Finite(output)) return new(PrecessionError.NumericalRange);
        var replay = new PrecessionReplay(position.X, position.Y, position.Z, direction, epoch, tt.Nanoseconds!.Value,
            kernel is null ? null : TimeKernelPin.Capture(kernel), AlgorithmVersion, TimeConverter.AlgorithmVersion,
            CoefficientSource, CoefficientSha256, PropagationReplay.CurrentRuntime, tt.PicosecondRemainder,
            3, CoordinateOutputBits.Capture(output)) { ExpectedOutputSha256 = ReplayOutputHash.Position(output) };
        return new PrecessionResult(output, replay);
    }

    private static bool Finite(Vector3d vector) =>
        double.IsFinite(vector.X) && double.IsFinite(vector.Y) && double.IsFinite(vector.Z);

    private static Vector3d AroundZ(Vector3d v, double angle)
    {
        var (s, c) = Math.SinCos(angle);
        return new(c * v.X - s * v.Y, s * v.X + c * v.Y, v.Z);
    }

    private static Vector3d AroundY(Vector3d v, double angle)
    {
        var (s, c) = Math.SinCos(angle);
        return new(c * v.X + s * v.Z, v.Y, -s * v.X + c * v.Z);
    }
}
