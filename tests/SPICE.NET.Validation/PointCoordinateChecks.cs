using System.Security.Cryptography;
using SpiceNet.Core;

internal static class PointCoordinateChecks
{
    internal static void Run()
    {
        CoordinatePoint[] points =
        [
            new RectangularPoint(3, -4, 12),
            new LatitudinalPoint(13, -Math.Atan2(4, 3), Math.Atan2(12, 5)),
            new CylindricalPoint(5, Math.Tau - Math.Atan2(4, 3), 12),
            new SphericalPoint(13, Math.Atan2(5, 12), -Math.Atan2(4, 3))
        ];
        foreach (var input in points)
        foreach (var target in Enum.GetValues<CoordinateRepresentation>())
        {
            var result = PointCoordinates.Convert(input, target);
            var expected = points[(int)target];
            if (!result.IsSuccess || result.Point!.GetType() != expected.GetType() ||
                !Near(result.Point.Components, expected.Components)) throw new Exception($"Coordinate pair {input} to {target}");
            var replay = result.Replay!;
            if (replay.Reproduce().Point != result.Point ||
                (replay with { ExpectedOutputSha256 = new string('0', 64) }).Reproduce().Error != PointCoordinateError.ReplayMismatch)
                throw new Exception("Point coordinate replay");
        }

        Check(new LatitudinalPoint(3, 1, Math.PI / 2), CoordinateRepresentation.Rectangular, new RectangularPoint(0, 0, 3));
        Check(new SphericalPoint(3, Math.PI, 1), CoordinateRepresentation.Cylindrical, new CylindricalPoint(0, 0, -3));
        Check(new RectangularPoint(0, -0.0, -3), CoordinateRepresentation.Spherical, new SphericalPoint(3, Math.PI, 0));
        Check(new RectangularPoint(0, -0.0, -0.0), CoordinateRepresentation.Spherical, new SphericalPoint(0, 0, 0));
        Check(new CylindricalPoint(0, 2, -1), CoordinateRepresentation.Latitudinal, new LatitudinalPoint(1, 0, -Math.PI / 2));
        Check(new SphericalPoint(0, 1, 2), CoordinateRepresentation.Latitudinal, new LatitudinalPoint(0, 0, 0));
        Check(new RectangularPoint(0, -1, 0), CoordinateRepresentation.Cylindrical, new CylindricalPoint(1, 3 * Math.PI / 2, 0));
        Check(new CylindricalPoint(0, 0, 1), CoordinateRepresentation.Spherical, new SphericalPoint(1, 0, 0));
        Check(new LatitudinalPoint(double.Epsilon, 1, 1.5), CoordinateRepresentation.Cylindrical,
            new CylindricalPoint(0, 0, double.Epsilon));
        Check(new CylindricalPoint(1, -double.Epsilon, 0), CoordinateRepresentation.Cylindrical,
            new CylindricalPoint(1, 0, 0));
        var tiny = PointCoordinates.Convert(new RectangularPoint(double.Epsilon, double.Epsilon, double.Epsilon),
            CoordinateRepresentation.Latitudinal);
        if (tiny.Point is not LatitudinalPoint tinyPoint || Math.Abs(tinyPoint.LatitudeRad - Math.Atan2(1, Math.Sqrt(2))) > 2e-16)
            throw new Exception("Subnormal rectangular direction");

        foreach (var invalid in new CoordinatePoint[] { new RectangularPoint(double.NaN, 0, 0),
            new LatitudinalPoint(1, 0, 2), new CylindricalPoint(-1, 0, 0), new SphericalPoint(1, -1, 0) })
            Failure(PointCoordinates.Convert(invalid, CoordinateRepresentation.Rectangular), PointCoordinateError.InvalidInput);
        Failure(PointCoordinates.Convert(new RectangularPoint(double.MaxValue, double.MaxValue, 1),
            CoordinateRepresentation.Cylindrical), PointCoordinateError.NumericalRange);
        Failure(PointCoordinates.Convert(null, CoordinateRepresentation.Cylindrical), PointCoordinateError.InvalidInput);
        Failure(PointCoordinates.Convert(points[0], (CoordinateRepresentation)42), PointCoordinateError.InvalidInput);
        var zero = PointCoordinates.Convert(new RectangularPoint(0, 0, 0), CoordinateRepresentation.Rectangular).Replay!;
        if (zero.ExpectedOutputSha256 != Convert.ToHexString(SHA256.HashData(new byte[28])) ||
            (zero with { Target = CoordinateRepresentation.Spherical }).Reproduce().Error != PointCoordinateError.ReplayMismatch)
            throw new Exception("Output hash must include the coordinate representation");
        CheckConventions();
        CheckCylindricalSouthPole();
        Console.WriteLine("PASS  16 point coordinate routes; poles, origin, subnormal direction, overflow and bit-exact replay");
    }

    private static void CheckConventions()
    {
        const double halfPi = Math.PI / 2;
        CoordinatePoint[] origins = [new RectangularPoint(-0.0, -0.0, -0.0), new LatitudinalPoint(-0.0, -1, -1),
            new CylindricalPoint(-0.0, -1, -0.0), new SphericalPoint(0, 2, 0)];
        CoordinatePoint[] canonicalOrigins = [new RectangularPoint(0, 0, 0), new LatitudinalPoint(0, 0, 0),
            new CylindricalPoint(0, 0, 0), new SphericalPoint(0, 0, 0)];
        CoordinatePoint[] negativeX = [new RectangularPoint(-1, -0.0, -0.0), new RectangularPoint(-1, 0, 0),
            new LatitudinalPoint(1, -Math.PI, -0.0), new CylindricalPoint(1, -Math.PI, -0.0),
            new SphericalPoint(1, halfPi, -Math.PI)];
        CoordinatePoint[] canonicalNegativeX = [new RectangularPoint(-1, 0, 0), new LatitudinalPoint(1, Math.PI, 0),
            new CylindricalPoint(1, Math.PI, 0), new SphericalPoint(1, halfPi, Math.PI)];
        foreach (var target in Enum.GetValues<CoordinateRepresentation>())
        {
            foreach (var source in origins) Check(source, target, canonicalOrigins[(int)target]);
            foreach (var source in negativeX) Check(source, target, canonicalNegativeX[(int)target]);
        }

        Check(new SphericalPoint(1, 1e-20, 1.2), CoordinateRepresentation.Latitudinal, new LatitudinalPoint(1, 0, halfPi));
        Check(new CylindricalPoint(1e-20, 1.2, -1), CoordinateRepresentation.Latitudinal, new LatitudinalPoint(1, 0, -halfPi));
        Check(new LatitudinalPoint(1, 1.2, Math.BitIncrement(-halfPi)), CoordinateRepresentation.Spherical,
            new SphericalPoint(1, Math.PI, 0));
        Check(new RectangularPoint(0, double.Epsilon, double.MaxValue), CoordinateRepresentation.Spherical,
            new SphericalPoint(double.MaxValue, 0, 0));
        foreach (double angle in new[] { Math.BitDecrement(halfPi), Math.BitIncrement(-halfPi) })
            Check(new LatitudinalPoint(1, 1.2, angle), CoordinateRepresentation.Latitudinal, new LatitudinalPoint(1, 1.2, angle));
        foreach (double angle in new[] { double.Epsilon, Math.BitDecrement(Math.PI) })
            Check(new SphericalPoint(1, angle, 1.2), CoordinateRepresentation.Spherical, new SphericalPoint(1, angle, 1.2));
        Console.WriteLine("PASS  coordinate conventions: positive zeros, positive pi, rounded poles, adjacent non-poles and idempotent hashes");
    }

    private static void CheckCylindricalSouthPole()
    {
        const CoordinateRepresentation target = CoordinateRepresentation.Spherical;
        foreach (double z in new[] { -double.Epsilon, -1, -double.MaxValue })
        foreach (double axisRadius in new[] { -0.0, 0.0 })
            Check(new CylindricalPoint(axisRadius, 1, z), target, new SphericalPoint(-z, Math.PI, 0));

        const string positivePiHash = "5DBF3436020ADCE1AB58A4EFBB7BF735415B9C72423461B6DFD5B5B01473E442";
        const string negativePiHash = "65FBD29E8B727817E0E49B05A50EC5A845744CC530687AF0E96124BAB3ACDC4C";
        foreach (var (axisRadius, colatitude, hash) in new[] { (-0.0, -Math.PI, negativePiHash), (0.0, Math.PI, positivePiHash) })
        {
            var input = new CylindricalPoint(axisRadius, 1, -1);
            var fresh = PointCoordinates.Convert(input, target).Replay!;
            if (fresh.ExpectedOutputSha256 != positivePiHash) throw new Exception("South pole output hash");
            foreach (var version in new[] { "point-coordinates/1", "point-coordinates/2" })
            {
                var saved = fresh with { Input = input, AlgorithmVersion = version, ExpectedOutputSha256 = hash };
                var replayed = saved.Reproduce();
                if (replayed.Replay != saved || !SameBits(replayed.Point!.Components, new Vector3d(1, colatitude, 0)))
                    throw new Exception($"Historical south pole replay {version}");
                CheckReplayInput(input, replayed.Replay!);
                if (hash != positivePiHash)
                    Failure((saved with { AlgorithmVersion = fresh.AlgorithmVersion }).Reproduce(), PointCoordinateError.ReplayMismatch);
            }
        }
        Console.WriteLine("PASS  cylindrical south pole: both zero signs, stable spherical output, v1 and v2 hashes");
    }

    private static bool Near(Vector3d a, Vector3d b) =>
        Math.Abs(a.X - b.X) <= 4e-15 && Math.Abs(a.Y - b.Y) <= 4e-15 && Math.Abs(a.Z - b.Z) <= 4e-15;

    private static void Check(CoordinatePoint input, CoordinateRepresentation target, CoordinatePoint expected)
    {
        var result = PointCoordinates.Convert(input, target);
        if (result.Point != expected || !SameBits(result.Point!.Components, expected.Components))
            throw new Exception($"Expected {expected} from {input} to {target}");
        var replay = result.Replay!;
        CheckReplayInput(input, replay);
        var repeated = PointCoordinates.Convert(result.Point, target);
        if (replay.AlgorithmVersion != "point-coordinates/3" || replay.SchemaVersion != 1 ||
            repeated.Replay?.ExpectedOutputSha256 != replay.ExpectedOutputSha256 ||
            !SameBits(replay.Reproduce().Point!.Components, expected.Components))
            throw new Exception($"Unstable coordinate result or replay for {input} to {target}");
    }

    private static void CheckReplayInput(CoordinatePoint input, PointCoordinateReplay replay)
    {
        if (input.GetType() != replay.Input.GetType() || !SameBits(input.Components, replay.Input.Components))
            throw new Exception($"Recorded input bits changed for {replay.AlgorithmVersion}: {input}");
    }

    private static bool SameBits(Vector3d left, Vector3d right) =>
        BitConverter.DoubleToInt64Bits(left.X) == BitConverter.DoubleToInt64Bits(right.X) &&
        BitConverter.DoubleToInt64Bits(left.Y) == BitConverter.DoubleToInt64Bits(right.Y) &&
        BitConverter.DoubleToInt64Bits(left.Z) == BitConverter.DoubleToInt64Bits(right.Z);

    private static void Failure(PointCoordinateResult result, PointCoordinateError error)
    {
        if (result.Error != error || result.Point is not null || result.Replay is not null)
            throw new Exception($"Expected empty coordinate failure {error}");
    }
}
