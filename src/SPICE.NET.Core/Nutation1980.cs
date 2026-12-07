using System.Text.Json.Serialization;

namespace SpiceNet.Core;

public enum NutationDirection { ModToTod, TodToMod, TodToTeme, TemeToTod }
public enum NutationError { InvalidInput, MissingTable, EpochConversionFailed, OutsideModelRange, NumericalRange, ReplayMismatch }
public sealed record NutationAngles(double LongitudeRad, double ObliquityRad, double MeanObliquityRad,
    double GeometricEquinoxRad, double EquationOfEquinoxes1994Rad);

public sealed record NutationReplay([property: JsonRequired] double X, [property: JsonRequired] double Y,
    [property: JsonRequired] double Z, [property: JsonRequired] NutationDirection Direction,
    [property: JsonRequired] TimeValue Epoch, [property: JsonRequired] long TtNanoseconds,
    [property: JsonRequired] TimeKernelPin? TimeKernel, [property: JsonRequired] string TimeAlgorithm,
    [property: JsonRequired] string Model, [property: JsonRequired] string TableId,
    [property: JsonRequired] string TableVersion, [property: JsonRequired] string TableSource,
    [property: JsonRequired] string TableSha256, [property: JsonRequired] string NumericRuntime, int TtPicosecondRemainder = 0)
{
    public int SchemaVersion { get; init; } = 1;
    public string? ExpectedOutputSha256 { get; init; }

    public NutationResult Reproduce(Nutation1980Table? table, LeapSecondsKernel? kernel = null)
    {
        if (SchemaVersion is not (1 or 2) || (SchemaVersion == 1) != (ExpectedOutputSha256 is null) ||
            Model != Nutation1980.AlgorithmVersion || (TimeAlgorithm != TimeConverter.AlgorithmVersion &&
            !(SchemaVersion == 1 && TimeConverter.IsLegacyDirectTt(TimeAlgorithm, Epoch, TimeKernel, TtPicosecondRemainder))) ||
            NumericRuntime != PropagationReplay.CurrentRuntime || TableId != Nutation1980Table.Id ||
            TableVersion != Nutation1980Table.Version || TableSource != Nutation1980Table.Source ||
            TableSha256 != Nutation1980Table.Sha256 || (TimeKernel is null) != (kernel is null) ||
            (kernel is not null && TimeKernel != TimeKernelPin.Capture(kernel)))
            return new(NutationError.ReplayMismatch);
        var result = Nutation1980.Transform(new(X, Y, Z), Epoch, Direction, table, kernel);
        if (result.Replay is { } replay && (replay.TtNanoseconds != TtNanoseconds ||
            replay.TtPicosecondRemainder != TtPicosecondRemainder ||
            SchemaVersion == 2 && replay.ExpectedOutputSha256 != ExpectedOutputSha256))
            return new(NutationError.ReplayMismatch);
        return result;
    }
}

public sealed class NutationResult
{
    public Vector3d? Position { get; }
    public NutationAngles? Angles { get; }
    public NutationReplay? Replay { get; }
    public NutationError? Error { get; }
    public TimeConversionError? TimeError { get; }
    public bool IsSuccess => Error is null;
    internal NutationResult(Vector3d value, NutationAngles angles, NutationReplay replay) =>
        (Position, Angles, Replay) = (value, angles, replay);
    internal NutationResult(NutationError error, TimeConversionError? cause = null) => (Error, TimeError) = (error, cause);
}

/// <summary>Position-only rotations. TEME uses Vallado's geometric equinox of date.</summary>
public static class Nutation1980
{
    public const string AlgorithmVersion = "iau1980-106-vallado-geometric/1";
    private const double Arcsecond = Math.PI / 648_000;

    public static NutationResult Transform(Vector3d vector, TimeValue? epoch, NutationDirection direction,
        Nutation1980Table? table, LeapSecondsKernel? kernel = null)
        => TransformCore(vector, epoch, direction, table, kernel, null, AlgorithmVersion);

    internal static NutationResult TransformCore(Vector3d vector, TimeValue? epoch, NutationDirection direction,
        Nutation1980Table? table, LeapSecondsKernel? kernel, NutationAngles? evaluated, string model)
    {
        if (table is null) return new(NutationError.MissingTable);
        if (!Enum.IsDefined(direction) || epoch is null || !Finite(vector)) return new(NutationError.InvalidInput);
        TimeValue tt;
        if (epoch.Scale == TimeScale.Tt && kernel is null)
        {
            if (!epoch.IsUniformCoordinate) return new(NutationError.InvalidInput);
            tt = epoch;
        }
        else
        {
            var conversion = TimeConverter.Convert(epoch, TimeScale.Tt, kernel);
            if (!conversion.IsSuccess) return new(NutationError.EpochConversionFailed, conversion.Error);
            tt = conversion.Value!;
        }
        if (!Precession1976.Covers(tt))
            return new(NutationError.OutsideModelRange);
        var a = evaluated ?? Evaluate(Precession1976.JulianCenturies(tt), table);
        double mean = a.MeanObliquityRad, trueObliquity = mean + a.ObliquityRad;
        Vector3d output = direction switch
        {
            NutationDirection.ModToTod => AroundX(AroundZ(AroundX(vector, -mean), a.LongitudeRad), trueObliquity),
            NutationDirection.TodToMod => AroundX(AroundZ(AroundX(vector, -trueObliquity), -a.LongitudeRad), mean),
            NutationDirection.TodToTeme => AroundZ(vector, -a.GeometricEquinoxRad),
            _ => AroundZ(vector, a.GeometricEquinoxRad)
        };
        if (!Finite(output)) return new(NutationError.NumericalRange);
        var replay = new NutationReplay(vector.X, vector.Y, vector.Z, direction, epoch, tt.Nanoseconds!.Value,
            kernel is null ? null : TimeKernelPin.Capture(kernel), TimeConverter.AlgorithmVersion, model,
            Nutation1980Table.Id, Nutation1980Table.Version, Nutation1980Table.Source, Nutation1980Table.Sha256,
            PropagationReplay.CurrentRuntime, tt.PicosecondRemainder)
        {
            SchemaVersion = 2,
            ExpectedOutputSha256 = ReplayOutputHash.Position(output)
        };
        return new(output, a, replay);
    }

    internal readonly record struct SeriesArguments(double Moon, double Sun, double Latitude, double Elongation, double Node);

    internal static SeriesArguments Arguments(double t)
    {
        double moon = Argument(t, 1325, 485866.733, 715922.633, 31.310, 0.064);
        double sun = Argument(t, 99, 1287099.804, 1292581.224, -0.577, -0.012);
        double latitude = Argument(t, 1342, 335778.877, 295263.137, -13.257, 0.011);
        double elongation = Argument(t, 1236, 1072261.307, 1105601.328, -6.891, 0.019);
        double node = Argument(t, -5, 450160.280, -482890.539, 7.455, 0.008);
        return new(moon, sun, latitude, elongation, node);
    }

    private static NutationAngles Evaluate(double t, Nutation1980Table table)
    {
        var arguments = Arguments(t);
        var psi = new CompensatedSum();
        var eps = new CompensatedSum();
        // This edition publishes the large amplitudes first. Start at the small terms.
        for (int i = table.Terms.Length - 1; i >= 0; i--)
        {
            Accumulate(t, arguments, table.Terms[i], ref psi, ref eps);
        }
        return Finish(t, arguments.Node, psi.Value, eps.Value);
    }

    internal static void Accumulate(double t, in SeriesArguments a, in Nutation1980Table.Term row,
        ref CompensatedSum psi, ref CompensatedSum eps)
    {
        double phase = row.Moon * a.Moon + row.Sun * a.Sun + row.Latitude * a.Latitude +
            row.Elongation * a.Elongation + row.Node * a.Node;
        var (s, c) = Math.SinCos(phase);
        psi.Add((row.Longitude + t * row.LongitudeRate) * s);
        eps.Add((row.Obliquity + t * row.ObliquityRate) * c);
    }

    internal static NutationAngles Finish(double t, double node, double psi, double eps)
    {
        double longitude = psi * (Arcsecond / 10000);
        double obliquity = eps * (Arcsecond / 10000);
        double mean = (84381.448 + t * (-46.8150 + t * (-0.00059 + t * 0.001813))) * Arcsecond;
        double geometric = longitude * Math.Cos(mean);
        double complementary = (0.00264 * Math.Sin(node) + 0.000063 * Math.Sin(2 * node)) * Arcsecond;
        return new(longitude, obliquity, mean, geometric, geometric + complementary);
    }

    private static double Argument(double t, int turns, double a, double b, double c, double d)
    {
        double polynomial = a + t * (b + t * (c + t * d));
        double partialTurn = Math.IEEERemainder(turns * t, 1);
        return Math.IEEERemainder(polynomial * Arcsecond + partialTurn * Math.Tau, Math.Tau);
    }

    internal struct CompensatedSum
    {
        private double sum, correction;
        public readonly double Value => sum + correction;
        public void Add(double value)
        {
            double combined = sum + value;
            correction += Math.Abs(sum) >= Math.Abs(value) ? (sum - combined) + value : (value - combined) + sum;
            sum = combined;
        }
    }

    private static Vector3d AroundX(Vector3d v, double angle)
    {
        var (s, c) = Math.SinCos(angle);
        return new(v.X, c * v.Y - s * v.Z, s * v.Y + c * v.Z);
    }

    private static Vector3d AroundZ(Vector3d v, double angle)
    {
        var (s, c) = Math.SinCos(angle);
        return new(c * v.X - s * v.Y, s * v.X + c * v.Y, v.Z);
    }

    private static bool Finite(Vector3d v) => double.IsFinite(v.X) && double.IsFinite(v.Y) && double.IsFinite(v.Z);
}
