using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace SpiceNet.Core;

/// <summary>Geodetic latitude, east longitude and ellipsoidal height on WGS 84.</summary>
public readonly record struct GeodeticPosition(
    [property: JsonRequired] double LatitudeRad,
    [property: JsonRequired] double LongitudeRad,
    [property: JsonRequired] double HeightKm);

/// <summary>Earth-centered, Earth-fixed Cartesian position in the WGS 84 reference system.</summary>
public readonly record struct Wgs84Cartesian(
    [property: JsonRequired] double XKm,
    [property: JsonRequired] double YKm,
    [property: JsonRequired] double ZKm);

public sealed record Wgs84EllipsoidPin(
    [property: JsonRequired] string Version,
    [property: JsonRequired] string Source,
    [property: JsonRequired] string Sha256,
    [property: JsonRequired] double SemiMajorAxisKm,
    [property: JsonRequired] double InverseFlattening);

public enum Wgs84Error { InvalidInput, OutsideDomain, InvalidSettings, IterationLimit, NumericalRange, ReplayMismatch }

public sealed record Wgs84Replay(
    [property: JsonRequired] GeodeticPosition? GeodeticInput,
    [property: JsonRequired] Wgs84Cartesian? CartesianInput,
    [property: JsonRequired] int MaxIterations,
    [property: JsonRequired] Wgs84EllipsoidPin Ellipsoid,
    [property: JsonRequired] string AlgorithmVersion,
    [property: JsonRequired] string NumericRuntime, int SchemaVersion = 1, string? ExpectedOutputBits = null)
{
    public string? ExpectedOutputSha256 { get; init; }

    public Wgs84Result Reproduce()
    {
        if (SchemaVersion is not (1 or 2 or 3) || (SchemaVersion == 1) != (ExpectedOutputBits is null) ||
            (SchemaVersion == 3) != (ExpectedOutputSha256 is not null) ||
            AlgorithmVersion != Wgs84Coordinates.AlgorithmVersion || NumericRuntime != PropagationReplay.CurrentRuntime ||
            Ellipsoid != Wgs84Coordinates.Ellipsoid || GeodeticInput.HasValue == CartesianInput.HasValue)
            return Wgs84Result.Fail(Wgs84Error.ReplayMismatch);
        var result = CartesianInput is { } cartesian ? Wgs84Coordinates.ToGeodetic(cartesian, MaxIterations) : MaxIterations == 0
            ? Wgs84Coordinates.ToCartesian(GeodeticInput!.Value)
            : Wgs84Result.Fail(Wgs84Error.ReplayMismatch);
        return result.IsSuccess && (SchemaVersion >= 2 && result.Replay!.ExpectedOutputBits != ExpectedOutputBits ||
            SchemaVersion == 3 && result.Replay!.ExpectedOutputSha256 != ExpectedOutputSha256)
            ? Wgs84Result.Fail(Wgs84Error.ReplayMismatch) : result;
    }
}

public sealed class Wgs84Result
{
    public bool IsSuccess => Error is null;
    public Wgs84Error? Error { get; }
    public GeodeticPosition? Geodetic { get; }
    public Wgs84Cartesian? Cartesian { get; }
    public int Iterations { get; }
    /// <summary>For an inverse result, measured norm of the difference after forward reconstruction, in km.</summary>
    public double? ReconstructionResidualKm { get; }
    public Wgs84Replay? Replay { get; }

    internal Wgs84Result(GeodeticPosition geodetic, Wgs84Cartesian cartesian, int iterations,
        double? residual, Wgs84Replay replay)
        => (Geodetic, Cartesian, Iterations, ReconstructionResidualKm, Replay) = (geodetic, cartesian, iterations, residual, replay);
    private Wgs84Result(Wgs84Error error) => Error = error;
    internal static Wgs84Result Fail(Wgs84Error error) => new(error);
}

/// <summary>Position conversions between two representations of the same Earth-fixed WGS 84 coordinates.</summary>
public static class Wgs84Coordinates
{
    public const string AlgorithmVersion = "wgs84-ellipsoid/1";
    private const double A = 6378.137; // km
    private const double InverseF = 298.257223563;
    private const double F = 1 / InverseF;
    private const double E2 = F * (2 - F);
    private const double B = A * (1 - F);
    private const double UnitRoundoff = 1.1102230246251565e-16;
    private const double HalfPi = Math.PI / 2;
    public static Wgs84EllipsoidPin Ellipsoid { get; } = new("NGA.STND.0036_1.0.0_WGS84",
        "https://earth-info.nga.mil/index.php?action=wgs84&dir=wgs84",
        Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(
            FormattableString.Invariant($"a_km={A:R}\ninv_f={InverseF:R}\n")))), A, InverseF);

    public static Wgs84Result ToCartesian(GeodeticPosition point)
    {
        if (!double.IsFinite(point.LatitudeRad) || !double.IsFinite(point.LongitudeRad) || !double.IsFinite(point.HeightKm))
            return Wgs84Result.Fail(Wgs84Error.InvalidInput);
        if (Math.Abs(point.LatitudeRad) > HalfPi || Math.Abs(point.LongitudeRad) > Math.PI || point.HeightKm <= -B)
            return Wgs84Result.Fail(Wgs84Error.OutsideDomain);
        var cartesian = Forward(point);
        double radius = Norm(cartesian);
        if (!double.IsFinite(radius)) return Wgs84Result.Fail(Wgs84Error.NumericalRange);
        if (radius < B / 2) return Wgs84Result.Fail(Wgs84Error.OutsideDomain);
        var bits = CoordinateOutputBits.Capture(point, cartesian, 0, null);
        var replay = new Wgs84Replay(point, null, 0, Ellipsoid, AlgorithmVersion, PropagationReplay.CurrentRuntime,
            3, bits) { ExpectedOutputSha256 = HashOutputBits(bits) };
        return new(point, cartesian, 0, null, replay);
    }

    private static Wgs84Cartesian Forward(GeodeticPosition point)
    {
        if (Math.Abs(point.LatitudeRad) == HalfPi)
            return new(0, 0, Math.CopySign(B + point.HeightKm, point.LatitudeRad));
        var (s, c) = Math.SinCos(point.LatitudeRad);
        var (sinLon, cosLon) = Math.SinCos(point.LongitudeRad);
        double n = A / Math.Sqrt(1 - E2 * s * s);
        double rho = (n + point.HeightKm) * c;
        return new(rho * cosLon, rho * sinLon, (n * (1 - E2) + point.HeightKm) * s);
    }

    /// <summary>Uses longitude zero on the polar axis; rejects the interior with geocentric radius less than b/2.</summary>
    public static Wgs84Result ToGeodetic(Wgs84Cartesian point, int maxIterations = 16)
    {
        if (maxIterations is < 1 or > 64) return Wgs84Result.Fail(Wgs84Error.InvalidSettings);
        if (!double.IsFinite(point.XKm) || !double.IsFinite(point.YKm) || !double.IsFinite(point.ZKm))
            return Wgs84Result.Fail(Wgs84Error.InvalidInput);
        double rho = double.Hypot(point.XKm, point.YKm);
        double radius = double.Hypot(rho, point.ZKm);
        if (!double.IsFinite(radius)) return Wgs84Result.Fail(Wgs84Error.NumericalRange);
        if (radius < B / 2) return Wgs84Result.Fail(Wgs84Error.OutsideDomain);

        int iterations = 0;
        GeodeticPosition geodetic;
        if (rho == 0)
        {
            geodetic = new(Math.CopySign(HalfPi, point.ZKm), 0, Math.Abs(point.ZKm) - B);
        }
        else
        {
            double longitude = Math.Atan2(point.YKm, point.XKm);
            double latitude = Math.Atan2(point.ZKm, rho * (1 - E2));
            while (true)
            {
                double sin = Math.Sin(latitude);
                double n = A / Math.Sqrt(1 - E2 * sin * sin);
                double next = Math.Atan2(point.ZKm + E2 * n * sin, rho);
                iterations++;
                double change = Math.Abs(next - latitude);
                latitude = next;
                if (change <= 4 * UnitRoundoff) break;
                if (iterations == maxIterations) return Wgs84Result.Fail(Wgs84Error.IterationLimit);
            }
            var (s, c) = Math.SinCos(latitude);
            // Project on the local outward normal. This avoids division by cos(latitude) near the poles.
            double height = (rho * c + point.ZKm * s) - A * Math.Sqrt(1 - E2 * s * s);
            geodetic = new(latitude, longitude, height);
        }
        var check = Forward(geodetic);
        double residual = Norm(new(check.XKm - point.XKm, check.YKm - point.YKm, check.ZKm - point.ZKm));
        if (!double.IsFinite(residual) || residual > 64 * UnitRoundoff * Math.Max(A, radius))
            return Wgs84Result.Fail(Wgs84Error.NumericalRange);
        var bits = CoordinateOutputBits.Capture(geodetic, point, iterations, residual);
        var replay = new Wgs84Replay(null, point, maxIterations, Ellipsoid, AlgorithmVersion, PropagationReplay.CurrentRuntime,
            3, bits) { ExpectedOutputSha256 = HashOutputBits(bits) };
        return new(geodetic, point, iterations, residual, replay);
    }

    private static string HashOutputBits(string bits) => Convert.ToHexString(SHA256.HashData(Convert.FromHexString(bits)));

    private static double Norm(Wgs84Cartesian p) => double.Hypot(double.Hypot(p.XKm, p.YKm), p.ZKm);
}
