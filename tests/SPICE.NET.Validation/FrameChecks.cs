using System.Text.Json;
using SpiceNet.Core;

internal static class FrameChecks
{
    public static void Run()
    {
        // IAU SOFA ANSI C issue 2023-10-11, t_sofa_c.c, WGS84 cases of t_gd2gc and t_gc2gd.
        var forward = Wgs84Coordinates.ToCartesian(new(-0.5, 3.1, 2.5));
        var xyz = forward.Cartesian ?? throw new InvalidOperationException($"WGS84 forward: {forward.Error}");
        Console.Write("WGS84 / SOFA gd2gc");
        Compare("x", xyz.XKm, -5599000.5577049947 / 1000, 1e-10, "km");
        Compare("y", xyz.YKm, 233011.67223479203 / 1000, 1e-10, "km");
        Compare("z", xyz.ZKm, -3040909.4706983363 / 1000, 1e-10, "km");
        Console.WriteLine();
        var inverse = Wgs84Coordinates.ToGeodetic(new(2000, 3000, 5244));
        var gd = inverse.Geodetic ?? throw new InvalidOperationException($"WGS84 inverse: {inverse.Error}");
        Console.Write("WGS84 / SOFA gc2gd");
        Compare("lat", gd.LatitudeRad, 0.97160184819075459, 1e-14, "rad");
        Compare("lon", gd.LongitudeRad, 0.9827937232473290680, 1e-14, "rad");
        Compare("height", gd.HeightKm, 331.4172461426059892 / 1000, 1e-11, "km");
        Console.WriteLine($"  reconstruction={inverse.ReconstructionResidualKm:E4} km; iterations={inverse.Iterations}");

        var equator = Wgs84Coordinates.ToCartesian(new(0, 0, 0));
        Require(equator.Cartesian == new Wgs84Cartesian(6378.137, 0, 0), "equator");
        foreach (int sign in new[] { -1, 1 })
        {
            var pole = Wgs84Coordinates.ToCartesian(new(sign * Math.PI / 2, -2.2, -1));
            var ecef = pole.Cartesian!.Value;
            Require(ecef.XKm == 0 && ecef.YKm == 0 && Math.Abs(ecef.ZKm - sign * (6356.752314245179 - 1)) < 2e-12, "pole");
            var back = Wgs84Coordinates.ToGeodetic(ecef).Geodetic;
            Require(back == new GeodeticPosition(sign * Math.PI / 2, 0, -1), "canonical polar inverse");
        }

        var cases = new[] { new GeodeticPosition(-1.5, -Math.PI, -0.4), new(0, Math.PI, 0),
            new(0.7, 2.6, 120000), new(Math.BitDecrement(Math.PI / 2), 1.2, 0.001), new(0.4, -1.4, -2500) };
        Parallel.ForEach(cases, new ParallelOptions { MaxDegreeOfParallelism = 4 }, p =>
        {
            var result = Wgs84Coordinates.ToCartesian(p);
            var q = Wgs84Coordinates.ToGeodetic(result.Cartesian!.Value);
            Require(q.Geodetic is { } round && Math.Abs(round.LatitudeRad - p.LatitudeRad) < 1e-14 &&
                Math.Abs(round.LongitudeRad - p.LongitudeRad) < 1e-14 && Math.Abs(round.HeightKm - p.HeightKm) < 1e-9, "round trip");
            CheckReplay(result);
            CheckReplay(q);
        });
        var replay = inverse.Replay!;
        ExpectFailure((replay with { Ellipsoid = replay.Ellipsoid with { InverseFlattening = 298 } }).Reproduce(),
            Wgs84Error.ReplayMismatch);
        ExpectFailure((replay with { NumericRuntime = "other" }).Reproduce(), Wgs84Error.ReplayMismatch);
        ExpectFailure((replay with { GeodeticInput = new(0, 0, 0) }).Reproduce(), Wgs84Error.ReplayMismatch);
        ExpectFailure(Wgs84Coordinates.ToGeodetic(new(0, 0, 0)), Wgs84Error.OutsideDomain);
        ExpectFailure(Wgs84Coordinates.ToGeodetic(new(1, 0, 0)), Wgs84Error.OutsideDomain);
        ExpectFailure(Wgs84Coordinates.ToCartesian(new(0, 0, -6000)), Wgs84Error.OutsideDomain);
        ExpectFailure(Wgs84Coordinates.ToCartesian(new(Math.PI, 0, 0)), Wgs84Error.OutsideDomain);
        ExpectFailure(Wgs84Coordinates.ToGeodetic(new(double.PositiveInfinity, 1, 2)), Wgs84Error.InvalidInput);
        ExpectFailure(Wgs84Coordinates.ToCartesian(new(0, double.NaN, 0)), Wgs84Error.InvalidInput);
        ExpectFailure(Wgs84Coordinates.ToGeodetic(new(double.MaxValue, double.MaxValue, 0)), Wgs84Error.NumericalRange);
        ExpectFailure(Wgs84Coordinates.ToGeodetic(new(2000, 3000, 5244), 0), Wgs84Error.InvalidSettings);
        ExpectFailure(Wgs84Coordinates.ToGeodetic(new(2000, 3000, 5244), 1), Wgs84Error.IterationLimit);
        Console.WriteLine("PASS  WGS84 axes, underground/near-pole/high-altitude round trips, JSON replay, fail-closed inputs and resources");
    }

    private static void CheckReplay(Wgs84Result result)
    {
        var replay = JsonSerializer.Deserialize<Wgs84Replay>(JsonSerializer.Serialize(result.Replay))!;
        var other = replay.Reproduce();
        Require(other.IsSuccess && result.Geodetic == other.Geodetic && result.Cartesian == other.Cartesian &&
            result.ReconstructionResidualKm == other.ReconstructionResidualKm && result.Iterations == other.Iterations,
            "JSON replay");
    }

    private static void ExpectFailure(Wgs84Result result, Wgs84Error expected)
        => Require(result.Error == expected && result.Cartesian is null && result.Geodetic is null && result.Replay is null, expected.ToString());

    private static void Compare(string component, double actual, double expected, double tolerance, string unit)
    {
        double error = Math.Abs(actual - expected);
        Console.Write($"  |d{component}|={error:E4} {unit}");
        Require(error <= tolerance, $"SOFA {component}: {error:R} {unit}");
    }

    private static void Require(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException($"WGS84 check failed: {label}");
    }
}
