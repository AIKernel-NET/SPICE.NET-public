using System.Text.Json.Serialization;

namespace SpiceNet.Core;

public enum CoordinateRepresentation { Rectangular = 0, Latitudinal = 1, Cylindrical = 2, Spherical = 3 }
public enum PointCoordinateError { InvalidInput, NumericalRange, ReplayMismatch }

/// <summary>A point in unchanged right-handed axes, with lengths in a common unit and angles in radians.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "system")]
[JsonDerivedType(typeof(RectangularPoint), "Rectangular")]
[JsonDerivedType(typeof(LatitudinalPoint), "Latitudinal")]
[JsonDerivedType(typeof(CylindricalPoint), "Cylindrical")]
[JsonDerivedType(typeof(SphericalPoint), "Spherical")]
public abstract record CoordinatePoint
{
    internal abstract Vector3d Components { get; }
}

public sealed record RectangularPoint([property: JsonRequired] double X, [property: JsonRequired] double Y,
    [property: JsonRequired] double Z) : CoordinatePoint
{
    internal override Vector3d Components => new(X, Y, Z);
}

public sealed record LatitudinalPoint([property: JsonRequired] double Radius, [property: JsonRequired] double LongitudeRad,
    [property: JsonRequired] double LatitudeRad) : CoordinatePoint
{
    internal override Vector3d Components => new(Radius, LongitudeRad, LatitudeRad);
}

public sealed record CylindricalPoint([property: JsonRequired] double RadiusFromAxis, [property: JsonRequired] double LongitudeRad,
    [property: JsonRequired] double Z) : CoordinatePoint
{
    internal override Vector3d Components => new(RadiusFromAxis, LongitudeRad, Z);
}

public sealed record SphericalPoint([property: JsonRequired] double Radius, [property: JsonRequired] double ColatitudeRad,
    [property: JsonRequired] double LongitudeRad) : CoordinatePoint
{
    internal override Vector3d Components => new(Radius, ColatitudeRad, LongitudeRad);
}

public sealed class PointCoordinateResult
{
    public CoordinatePoint? Point { get; }
    public PointCoordinateReplay? Replay { get; }
    public PointCoordinateError? Error { get; }
    public bool IsSuccess => Error is null;

    internal PointCoordinateResult(PointCoordinateError error) => Error = error;
    internal PointCoordinateResult(CoordinatePoint point, PointCoordinateReplay replay) => (Point, Replay) = (point, replay);
}

public sealed record PointCoordinateReplay([property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] CoordinatePoint Input, [property: JsonRequired] CoordinateRepresentation Target,
    [property: JsonRequired] string AlgorithmVersion, [property: JsonRequired] string NumericRuntime,
    [property: JsonRequired] string ExpectedOutputSha256)
{
    public PointCoordinateResult Reproduce()
    {
        if (SchemaVersion != 1 || NumericRuntime != PropagationReplay.CurrentRuntime ||
            ExpectedOutputSha256 is not { Length: 64 })
            return new(PointCoordinateError.ReplayMismatch);
        var result = PointCoordinates.Convert(Input, Target, AlgorithmVersion);
        return result.IsSuccess && result.Replay!.ExpectedOutputSha256 == ExpectedOutputSha256
            ? result : new(PointCoordinateError.ReplayMismatch);
    }
}

/// <summary>Convert the representation of one point without changing its origin, axes or length unit.</summary>
public static class PointCoordinates
{
    public const string AlgorithmVersion = "point-coordinates/3";
    private const string Version1 = "point-coordinates/1";
    private const string Version2 = "point-coordinates/2";
    private const double HalfPi = Math.PI / 2;

    public static PointCoordinateResult Convert(CoordinatePoint? input, CoordinateRepresentation target) =>
        Convert(input, target, AlgorithmVersion);

    internal static PointCoordinateResult Convert(CoordinatePoint? input, CoordinateRepresentation target, string algorithmVersion)
    {
        if (algorithmVersion is not (AlgorithmVersion or Version1 or Version2))
            return new(PointCoordinateError.ReplayMismatch);
        if (input is null || !Enum.IsDefined(target) || !Finite(input.Components))
            return new(PointCoordinateError.InvalidInput);
        CoordinatePoint? output = input switch
        {
            RectangularPoint p => FromRectangular(p, target),
            CylindricalPoint p when p.RadiusFromAxis >= 0 => FromCylindrical(p, target, algorithmVersion),
            LatitudinalPoint p when p.Radius >= 0 && Math.Abs(p.LatitudeRad) <= HalfPi =>
                FromAngular(p.Radius, p.LongitudeRad, p.LatitudeRad, true, target),
            SphericalPoint p when p.Radius >= 0 && p.ColatitudeRad is >= 0 and <= Math.PI =>
                FromAngular(p.Radius, p.LongitudeRad, p.ColatitudeRad, false, target),
            _ => null
        };
        if (output is null) return new(PointCoordinateError.InvalidInput);
        if (!Finite(output.Components)) return new(PointCoordinateError.NumericalRange);
        if (algorithmVersion != Version1) output = Canonicalize(output);
        return new(output, new(1, input, target, algorithmVersion, PropagationReplay.CurrentRuntime,
            ReplayOutputHash.Coordinate(target, output.Components)));
    }

    // Apply the convention to the rounded output. Version 1 replay uses the original bits above.
    private static CoordinatePoint Canonicalize(CoordinatePoint point) => point switch
    {
        RectangularPoint p => new RectangularPoint(PositiveZero(p.X), PositiveZero(p.Y), PositiveZero(p.Z)),
        CylindricalPoint p => new CylindricalPoint(PositiveZero(p.RadiusFromAxis),
            PositiveZero(p.LongitudeRad), PositiveZero(p.Z)),
        LatitudinalPoint p => new LatitudinalPoint(PositiveZero(p.Radius),
            CanonicalLongitude(p.LongitudeRad, Math.Abs(p.LatitudeRad) == HalfPi), PositiveZero(p.LatitudeRad)),
        SphericalPoint p => new SphericalPoint(PositiveZero(p.Radius), PositiveZero(p.ColatitudeRad),
            CanonicalLongitude(p.LongitudeRad, p.ColatitudeRad is 0 or Math.PI)),
        _ => throw new InvalidOperationException("Unexpected output coordinate representation.")
    };

    private static double PositiveZero(double value) => value == 0 ? 0d : value;

    private static double CanonicalLongitude(double longitude, bool atPole)
    {
        if (atPole || longitude == 0) return 0;
        return longitude == -Math.PI ? Math.PI : longitude;
    }

    private static bool Finite(Vector3d values) =>
        double.IsFinite(values.X) && double.IsFinite(values.Y) && double.IsFinite(values.Z);

    private static CoordinatePoint FromRectangular(RectangularPoint p, CoordinateRepresentation target)
    {
        if (target == CoordinateRepresentation.Rectangular) return p;
        bool onAxis = p.X == 0 && p.Y == 0;
        double longitude = onAxis ? 0 : Math.Atan2(p.Y, p.X);
        if (target == CoordinateRepresentation.Cylindrical)
            return new CylindricalPoint(double.Hypot(p.X, p.Y), Longitude(longitude, true), p.Z);

        // Scaling by a power of two retains the direction even when the unscaled lengths are subnormal.
        double max = Math.Max(Math.Abs(p.X), Math.Max(Math.Abs(p.Y), Math.Abs(p.Z)));
        if (max == 0) return AngularPoint(0, 0, 0, 0, target);
        int exponent = Math.ILogB(max);
        double plane = double.Hypot(Math.ScaleB(p.X, -exponent), Math.ScaleB(p.Y, -exponent));
        double z = Math.ScaleB(p.Z, -exponent);
        double radius = Math.ScaleB(double.Hypot(plane, z), exponent);
        return AngularPoint(radius, longitude, plane, z, target);
    }

    private static CoordinatePoint FromCylindrical(CylindricalPoint p, CoordinateRepresentation target, string algorithmVersion)
    {
        double longitude = p.RadiusFromAxis == 0 ? 0 : p.LongitudeRad;
        // atan2(-0, negative z) gives -pi. Only historical replays retain that sign.
        double plane = target == CoordinateRepresentation.Spherical && algorithmVersion == AlgorithmVersion
            ? PositiveZero(p.RadiusFromAxis) : p.RadiusFromAxis;
        return target switch
        {
            CoordinateRepresentation.Rectangular => Rectangular(p.RadiusFromAxis, longitude, p.Z),
            CoordinateRepresentation.Cylindrical => new CylindricalPoint(p.RadiusFromAxis, Longitude(longitude, true), p.Z),
            _ => AngularPoint(double.Hypot(p.RadiusFromAxis, p.Z), longitude, plane, p.Z, target)
        };
    }

    private static CoordinatePoint AngularPoint(double radius, double longitude, double plane, double z,
        CoordinateRepresentation target)
    {
        longitude = Longitude(longitude, false);
        return target == CoordinateRepresentation.Latitudinal
            ? new LatitudinalPoint(radius, longitude, radius == 0 ? 0 : Math.Atan2(z, plane))
            : new SphericalPoint(radius, radius == 0 ? 0 : Math.Atan2(plane, z), longitude);
    }

    private static CoordinatePoint FromAngular(double radius, double longitude, double angle, bool latitude,
        CoordinateRepresentation target)
    {
        bool pole = latitude ? Math.Abs(angle) == HalfPi : angle is 0 or Math.PI;
        if (radius == 0 || pole) longitude = 0;
        if (target == CoordinateRepresentation.Latitudinal)
        {
            double outputLatitude = latitude ? angle : HalfPi - angle;
            return new LatitudinalPoint(radius, Longitude(longitude, false), radius == 0 ? 0 : outputLatitude);
        }
        if (target == CoordinateRepresentation.Spherical)
        {
            double outputColatitude = latitude ? HalfPi - angle : angle;
            return new SphericalPoint(radius, radius == 0 ? 0 : outputColatitude, Longitude(longitude, false));
        }

        var (sin, cos) = SinCos(angle);
        double plane = radius * (latitude ? cos : sin);
        double z = radius * (latitude ? sin : cos);
        return target == CoordinateRepresentation.Cylindrical
            ? new CylindricalPoint(plane, plane == 0 ? 0 : Longitude(longitude, true), z) : Rectangular(plane, longitude, z);
    }

    private static RectangularPoint Rectangular(double plane, double longitude, double z)
    {
        var (sin, cos) = SinCos(longitude);
        return new(plane * cos, plane * sin, z);
    }

    private static double Longitude(double angle, bool positive)
    {
        if (angle == 0) return 0;
        if (positive && angle is >= 0 and <= Math.Tau) return angle == Math.Tau ? 0 : angle;
        if (Math.Abs(angle) > Math.PI)
        {
            var (sin, cos) = SinCos(angle);
            angle = Math.Atan2(sin, cos);
        }
        if (!positive || angle >= 0) return angle;
        double wrapped = angle + Math.Tau;
        return wrapped == Math.Tau ? 0 : wrapped;
    }

    private static (double Sin, double Cos) SinCos(double angle)
    {
        double abs = Math.Abs(angle);
        if (abs == HalfPi) return (Math.CopySign(1, angle), 0);
        if (abs == 3 * HalfPi) return (-Math.CopySign(1, angle), 0);
        if (abs == Math.PI) return (0, -1);
        if (abs == Math.Tau || abs == 0) return (0, 1);
        return Math.SinCos(angle);
    }
}
