using SpiceNet.Core;

internal static class GroupOneChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Group 1: " + message);
    }
    private static double Distance(Vector3d a, Vector3d b) =>
        double.Hypot(double.Hypot(a.X - b.X, a.Y - b.Y), a.Z - b.Z);
    private static double MatrixError(Matrix3d a, Matrix3d b) =>
        Math.Max(Distance(a.RowX, b.RowX), Math.Max(Distance(a.RowY, b.RowY), Distance(a.RowZ, b.RowZ)));

    internal static void Run()
    {
        CheckRotations();
        CheckAxisAngleBoundaries();
        CheckConics();
        CheckUtc();
        CheckReplay();
        CheckHistoricalUtilities();
    }

    private static void CheckRotations()
    {
        var axes = Enum.GetValues<CartesianAxis>();
        var x = CartesianAxis.X; var y = CartesianAxis.Y; var z = CartesianAxis.Z;
        double worst = 0;
        foreach (var a in axes)
            foreach (var b in axes)
                foreach (var c in axes)
                {
                    if (a == b || b == c) continue;
                    foreach (double mid in a == c ? new[] { 1e-8, 0.75, Math.PI - 1e-8 } : new[] { -Math.PI / 2 + 1e-8, 0.0, Math.PI / 2 - 1e-8 })
                    {
                        var angles = new EulerAngles(0.4, mid, -0.9);
                        var matrix = RotationGeometry.FromEuler(a, b, c, angles).Value!.Value;
                        var recovered = RotationGeometry.ToEuler(matrix, a, b, c).Value!.Value;
                        var again = RotationGeometry.FromEuler(a, b, c, recovered).Value!.Value;
                        double diff = MatrixError(matrix, again);
                        worst = Math.Max(worst, diff);
                        Require(diff < 2e-14 && Math.Abs(recovered.Left - angles.Left) < 2e-14 &&
                            Math.Abs(recovered.Right - angles.Right) < 2e-14 && Math.Abs(recovered.Middle - mid) < 2e-14, "Euler round trip");
                        var axis = RotationGeometry.ToAxisAngle(matrix).Value!.Value;
                        // Rodrigues' formula on each basis vector independently reconstructs the active rotation.
                        foreach (var u in new[] { new Vector3d(1, 0, 0), new Vector3d(0, 1, 0), new Vector3d(0, 0, 1) })
                        {
                            var n = axis.Axis;
                            var cross = new Vector3d(n.Y * u.Z - n.Z * u.Y, n.Z * u.X - n.X * u.Z, n.X * u.Y - n.Y * u.X);
                            var (sn, cs) = Math.SinCos(axis.AngleRad);
                            double k = (1 - cs) * (n.X * u.X + n.Y * u.Y + n.Z * u.Z);
                            var rotated = new Vector3d(cs * u.X + sn * cross.X + k * n.X, cs * u.Y + sn * cross.Y + k * n.Y, cs * u.Z + sn * cross.Z + k * n.Z);
                            Require(Distance(rotated, matrix.Apply(u)) < 3e-14, "axis-angle reconstruction");
                        }
                    }
                    CheckEulerBoundaries(a, b, c);
                }
        var oracle = RotationGeometry.FromEuler(z, y, x, new(0.4, -0.2, 0.7)).Value!.Value;
        Require(MatrixError(oracle, new(new(0.90270109637546, 0.17996039094161537, 0.39082603328678545),
            new(-0.3816559020950483, 0.754306516817508, 0.5341913992967814),
            new(-0.19866933079506122, -0.6313762241158432, 0.7495962650805187))) < 5e-15, "N0067 eul2m");
        foreach (double angle in new[] { 0, Math.Tau, -Math.Tau, Math.PI })
            Require(RotationGeometry.ToAxisAngle(RotationGeometry.FromEuler(z, y, x, new(angle, 0, 0)).Value!.Value).Error ==
                RotationError.IndeterminateAxis, "nonunique oriented axis");
        var frame = RotationGeometry.FromTwoVectors(new(2, 1, -1), y, new(3, -2, 5), x).Value!.Value;
        Require(MatrixError(frame, new(new(.5419278146034048, -.2980602980318727, .785795331174937),
            new(.8164965809277261, .4082482904638631, -.4082482904638631),
            new(-.19911699347999154, .8628403050799635, .46460631811998027))) < 5e-15, "N0067 twovec");
        Require(RotationGeometry.FromTwoVectors(new(1, 0, 0), x, new(-3, 0, 0), z).Error == RotationError.CollinearDirections &&
            RotationGeometry.FromTwoVectors(new(double.MaxValue, 0, 0), x, new(0, double.Epsilon, 0), y).Value.HasValue &&
            RotationGeometry.ToAxisAngle(new(new(1, 0, 0), new(0, 1, 0), new(0, 0, -1))).Error == RotationError.NotARotation,
            "invalid reflection, parallel and extreme vectors");
        var first = new Vector3d(1, 1, 1);
        var next = new Vector3d(1 + 1e-13, 1 - 2e-13, 1);
        // Exact differences from 1 by Sterbenz's lemma. The cross product is (-dy, dx, dy-dx).
        double dx = next.X - 1, dy = next.Y - 1;
        var normal = new Vector3d(-dy, dx, dy - dx);
        var unitNormal = RotationGeometry.Scale(normal, 1 / RotationGeometry.Length(normal));
        foreach (var a in axes)
            foreach (var b in axes)
            {
                if (a == b) continue;
                var basis = RotationGeometry.FromTwoVectors(first, a, next, b).Value!.Value;
                var orientation = RotationGeometry.Cross(basis.Row((int)a), basis.Row((int)b));
                Require(Distance(orientation, unitNormal) <= 1e-12, $"nearly parallel plane {a}{b}");
                var repeated = RotationGeometry.FromTwoVectors(basis.Row((int)a), a, basis.Row((int)b), b).Value!.Value;
                Require(MatrixError(basis, repeated) <= 1e-12, $"two-vector frame round trip {a}{b}");
            }
        CheckFrameBoundaries(axes);
        var stretchedIdentity = new Matrix3d(new(1 + 5e-13, 0, 0), new(0, 1, 0), new(0, 0, 1));
        Require(RotationGeometry.ToEuler(stretchedIdentity, x, y, x).Error == RotationError.NotARotation,
            "reconstruction tolerance does not expand the rotation input domain");
        var small = RotationGeometry.FromEuler(x, y, x, new(0, 1e-4, 0)).Value!.Value;
        foreach (double delta in new[] { 5e-17, 2e-16 })
            RequireReconstruction(small with { RowY = small.RowY with { X = delta } }, x, y, x);
        var q = RotationGeometry.FromEuler(x, y, z, new(.3, .6, -.4)).Value!.Value;
        Matrix3d Product(Matrix3d left, Matrix3d right)
        {
            var columns = right.Transpose();
            return new(columns.Apply(left.RowX), columns.Apply(left.RowY), columns.Apply(left.RowZ));
        }
        foreach (var (c, mid) in new[] { (x, 1e-14), (z, Math.PI / 2 - 1e-14) })
        {
            var exact = RotationGeometry.FromEuler(x, y, c, new(.4, mid, -.9)).Value!.Value;
            var carried = Product(Product(exact, q), q.Transpose());
            Require(MatrixError(exact, carried) < 1e-15, "rounding in a change of basis near a singularity");
            RequireReconstruction(carried, x, y, c);
        }
        Console.WriteLine($"PASS  12 Euler orders, 24 singular representatives, 36 regular round trips, maximum regular matrix row error {worst:R}, axis extraction and 6 frame assignments");
    }

    private static void CheckFrameBoundaries(CartesianAxis[] axes)
    {
        var reviewPrimary = new Vector3d(.004127272872313625, -.9664815310232721, .75710391521319);
        var reviewPlane = new Vector3d(.004055326845112224, -.9665015963241488, .7570777663236892);
        // Reference from the exact rational cross product of the binary64 inputs.
        var reviewNormal = new Vector3d(.4164860310236094, -.5595427703380364, -.7165551438128377);
        var x = new Vector3d(1, 0, 0); var z = new Vector3d(0, 0, 1);
        foreach (var a in axes)
            foreach (var b in axes)
            {
                if (a == b) continue;
                foreach (var (primary, other, normal) in new[] {
                    (reviewPrimary, reviewPlane, reviewNormal),
                    (x, new Vector3d(1, double.Epsilon, 0), z),
                    (x, new Vector3d(-1, double.Epsilon, 0), z),
                    (new Vector3d(double.MaxValue, double.Epsilon, 0),
                        new Vector3d(double.MaxValue, -double.Epsilon, 0), new Vector3d(0, 0, -1)),
                    (new Vector3d(double.Epsilon, double.Epsilon, 0),
                        new Vector3d(double.Epsilon, 2 * double.Epsilon, 0), z) })
                {
                    var basis = RotationGeometry.FromTwoVectors(primary, a, other, b).Value;
                    Require(basis.HasValue, $"constructible frame {a}{b}");
                    var m = basis!.Value;
                    Require(Distance(RotationGeometry.Cross(m.Row((int)a), m.Row((int)b)), normal) <= 1e-12 &&
                        Distance(RotationGeometry.Cross(m.RowX, m.RowY), m.RowZ) <= 1e-12, $"oriented plane {a}{b}");
                    var gram = new Matrix3d(m.Apply(m.RowX), m.Apply(m.RowY), m.Apply(m.RowZ));
                    double scale = Math.Max(Math.Abs(primary.X), Math.Max(Math.Abs(primary.Y), Math.Abs(primary.Z)));
                    var scaled = new Vector3d(primary.X / scale, primary.Y / scale, primary.Z / scale);
                    var direction = RotationGeometry.Scale(scaled, 1 / RotationGeometry.Length(scaled));
                    Require(MatrixError(gram, new(x, new(0, 1, 0), z)) <= 1e-12 &&
                        Distance(m.Row((int)a), direction) <= 1e-12, $"orthonormal primary {a}{b}");
                }
                foreach (var sign in new[] { -1, 1 })
                    Require(RotationGeometry.FromTwoVectors(new(1, -2, 3), a, new(sign * .5, -sign, sign * 1.5), b).Error ==
                        RotationError.CollinearDirections, $"exact collinearity {a}{b}");
            }
    }

    private static EulerAngles RequireReconstruction(Matrix3d input, CartesianAxis a, CartesianAxis b, CartesianAxis c)
    {
        var result = RotationGeometry.ToEuler(input, a, b, c);
        Require(result.Value.HasValue, $"Euler {a}{b}{c}: {result.Error}");
        var angles = result.Value!.Value;
        Require(MatrixError(input, RotationGeometry.FromEuler(a, b, c, angles).Value!.Value) <= 1e-12,
            $"Euler row reconstruction {a}{b}{c}");
        return angles;
    }

    private static void CheckEulerBoundaries(CartesianAxis a, CartesianAxis b, CartesianAxis c)
    {
        foreach (double pole in a == c ? new[] { 0d, Math.PI } : new[] { -Math.PI / 2, Math.PI / 2 })
        {
            var locked = RotationGeometry.FromEuler(a, b, c, new(.5, pole, 0)).Value!.Value;
            var representative = RequireReconstruction(locked, a, b, c);
            Require(BitConverter.DoubleToInt64Bits(representative.Left) == 0 && representative.Middle == pole,
                $"positive zero left angle at pole {a}{b}{c}");
            double near = pole > 0 ? pole - 1e-14 : pole + 1e-14;
            var input = RotationGeometry.FromEuler(a, b, c, new(.4, near, -.9)).Value!.Value;
            RequireReconstruction(input, a, b, c);
            double adjacent = pole > 0 ? Math.BitDecrement(pole) : Math.BitIncrement(pole);
            RequireReconstruction(RotationGeometry.FromEuler(a, b, c, new(.4, adjacent, -.9)).Value!.Value, a, b, c);

            // Add the review's 8e-15 perturbation in the (a,b) element, in each axis ordering.
            var rows = new[] { locked.RowX, locked.RowY, locked.RowZ };
            var row = rows[(int)a];
            rows[(int)a] = b switch { CartesianAxis.X => row with { X = 8e-15 }, CartesianAxis.Y => row with { Y = 8e-15 }, _ => row with { Z = 8e-15 } };
            var perturbed = new Matrix3d(rows[0], rows[1], rows[2]);
            RequireReconstruction(perturbed, a, b, c);
            foreach (double scaleError in new[] { 5e-13, 2e-12 })
            {
                var invalid = locked with { RowX = RotationGeometry.Scale(locked.RowX, 1 + scaleError) };
                Require(RotationGeometry.ToEuler(invalid, a, b, c).Error == RotationError.NotARotation,
                    $"nonrotation near lock {a}{b}{c}");
            }
        }
    }

    private static void CheckAxisAngleBoundaries()
    {
        static Matrix3d Rodrigues(Vector3d n, double angle)
        {
            var (s, c) = Math.SinCos(angle);
            double k = 1 - c;
            return new(new(c + k*n.X*n.X, k*n.X*n.Y - s*n.Z, k*n.X*n.Z + s*n.Y),
                new(k*n.Y*n.X + s*n.Z, c + k*n.Y*n.Y, k*n.Y*n.Z - s*n.X),
                new(k*n.Z*n.X - s*n.Y, k*n.Z*n.Y + s*n.X, c + k*n.Z*n.Z));
        }
        var vectors = new[] { new Vector3d(-1, 2, 3), new Vector3d(2, -3, 1), new Vector3d(3, 1, -2) };
        foreach (var v in vectors)
        {
            var n = RotationGeometry.Scale(v, 1 / RotationGeometry.Length(v));
            foreach (double angle in new[] { 0, 1e-14, 1e-8, Math.PI/2, Math.PI-1e-8, Math.PI-1e-14, Math.PI })
            {
                var matrix = Rodrigues(n, angle);
                var recovered = RotationGeometry.ToAxisAngle(matrix);
                if (angle == 0 || angle == Math.PI)
                    Require(recovered.Error == RotationError.IndeterminateAxis, "undefined oriented axis");
                else
                    Require(recovered.Value is { } result && MatrixError(matrix, Rodrigues(result.Axis, result.AngleRad)) <= 1e-12,
                        $"axis-angle reconstruction at {angle:R}");
            }
        }
    }

    private static void CheckConics()
    {
        var seed = new ConicElements(7000, .4, .7, .8, .9, -.4, 123, 398600.4418);
        // CSPICE N0067 conics_c states in J2000, at the element epoch.
        var references = new[]{new CartesianState(new(5665.720336194436,5529.703958462669,-178.36058181889803),new(-5.603928238394865,2.967810198583854,5.127603464994097)),
            new(new(4756.050046415431,6395.8458969393305,879.5573493721713),new(-8.249683223817287,.9191718785694079,5.52402513621985)),
            new(new(12479.762647842284,4854.951333187304,-4691.509707880761),new(-6.599289149352945,2.4479143883011814,5.423931730570338))};
        double worstR = 0, worstV = 0;
        int count = 0;
        foreach (double e in new[] { .4, 1, 1.4 })
        {
            var reference = references[count++];
            foreach (double m in new[] { -.4, 0, .9, -3.0 })
            {
                var input = seed with { Eccentricity = e, MeanAnomalyRad = m };
                Require(OsculatingConics.ToState(input, out var state) == null, "conic forward");
                if (m == -.4) Require(Distance(state!.PositionKm, reference.PositionKm) < 2e-10 &&
                    Distance(state.VelocityKmPerSecond, reference.VelocityKmPerSecond) < 2e-13, "N0067 conics");
                if (e == 1) Require(OsculatingConics.FromState(state, 123, seed.Gm, out _) == ConicError.AmbiguousConic, "automatic parabola");
                Require(OsculatingConics.FromState(state, 123, seed.Gm, out var recovered, e == 1) == null, "conic inverse");
                Require(Math.Abs(recovered!.PeriapsisKm - input.PeriapsisKm) < 2e-9 && Math.Abs(recovered.Eccentricity - e) < 1e-13 &&
                    Math.Abs(recovered.InclinationRad - input.InclinationRad) < 1e-13 && Math.Abs(recovered.AscendingNodeRad - input.AscendingNodeRad) < 1e-13 &&
                    Math.Abs(recovered.ArgumentOfPeriapsisRad - input.ArgumentOfPeriapsisRad) < 1e-13 &&
                    Math.Abs(e < 1 ? Math.IEEERemainder(recovered.MeanAnomalyRad - m, Math.Tau) : recovered.MeanAnomalyRad - m) < 1e-12,
                    "eight-element round trip");
                Require(OsculatingConics.ToState(recovered, out var again) == null, "conic repeated");
                worstR = Math.Max(worstR, Distance(state!.PositionKm, again!.PositionKm));
                worstV = Math.Max(worstV, Distance(state.VelocityKmPerSecond, again.VelocityKmPerSecond));
                if (e != 1) Require(OsculatingConics.FromState(state, 123, seed.Gm, out _, true) == ConicError.InvalidInput, "contradictory parabolic declaration");
            }
        }
        Require(worstR < 5e-9 && worstV < 2e-12, "state round trip");
        var ellipse = new EllipticElements(10000, .3, .7, .8, .9, .4, 123);
        foreach (double e in new[] { Math.BitDecrement(1d), Math.BitIncrement(1d) })
        {
            Require(OsculatingConics.ToState(seed with { Eccentricity = e, MeanAnomalyRad = 0 }, out var edge) == null &&
                OsculatingConics.FromState(edge, 123, seed.Gm, out _) == ConicError.AmbiguousConic,
                "adjacent binary64 eccentricities cannot be classified from the state");
        }
        Require(OsculatingConics.ToState(seed with { Eccentricity = 0.99999999, MeanAnomalyRad = -1e-12 }, out var unresolved) == null &&
            OsculatingConics.FromState(unresolved, 123, seed.Gm, out _) == ConicError.UnresolvedRoundTrip,
            "rounding the canonical elliptic mean anomaly near 2π must not publish a different state");
        Require(OsculatingConics.FromElliptic(ellipse, seed.Gm, out var eight) == null && eight!.PeriapsisKm == 7000 &&
            OsculatingConics.ToElliptic(eight, out var back) == null && back == ellipse, "elliptic type bridge");
        CheckEllipticLengthLimits(ellipse);
        Require(OsculatingConics.ToElliptic(seed with { Eccentricity = 1 }, out _) == ConicError.NotElliptic &&
            OsculatingConics.ToState(seed with { Eccentricity = 0 }, out _) == ConicError.UndefinedPeriapsis &&
            OsculatingConics.ToState(seed with { InclinationRad = Math.PI }, out _) == ConicError.UndefinedNode &&
            OsculatingConics.FromState(new(new(1, 0, 0), new(2, 0, 0)), 0, 1, out _) == ConicError.UndefinedOrbitalPlane,
            "degenerate classical elements");
        Console.WriteLine($"PASS  conics: 12 round trips, maximum position {worstR:R} km, velocity {worstV:R} km/s; 3 N0067 states and elliptic bridge");
    }

    private static void CheckEllipticLengthLimits(EllipticElements ellipse)
    {
        // Lengths in units of the smallest positive binary64. Near the tolerance boundary one unit
        // of reconstruction error is excessive below 2^43 units and acceptable above 2^43 units.
        const long boundary = 1L << 43, minNormal = 1L << 52;
        double nearOne = 1 - Math.ScaleB(1, -52);
        foreach (var (units, e) in new[] { (3L, .5), (5L, .5), (7L, .75), (9L, .75),
            (boundary - 1, .5), (minNormal + boundary, nearOne) })
        {
            var input = ellipse with { SemiMajorAxisKm = units * double.Epsilon, Eccentricity = e };
            Require(OsculatingConics.FromElliptic(input, 1, out var rejected) == ConicError.UnresolvedRoundTrip && rejected == null,
                $"unrecoverable semimajor axis {units} at eccentricity {e:R}");
        }
        foreach (var (units, e, recoveredUnits) in new[] { (4L, .5, 4L), (8L, .75, 8L), (boundary + 1, .5, boundary),
            (minNormal, nearOne, minNormal), (minNormal + 1, nearOne, minNormal) })
        {
            var input = ellipse with { SemiMajorAxisKm = units * double.Epsilon, Eccentricity = e };
            Require(OsculatingConics.FromElliptic(input, 1, out var elements) == null &&
                OsculatingConics.ToElliptic(elements, out var recovered) == null &&
                recovered == (input with { SemiMajorAxisKm = recoveredUnits * double.Epsilon }),
                $"recoverable semimajor axis {units} at eccentricity {e:R}");
        }
        // Check the reverse entry point at the upper limit and its first overflowing neighbour.
        var last = new ConicElements(double.MaxValue / 2, .5, .7, .8, .9, .4, 123, 1);
        Require(OsculatingConics.ToElliptic(last, out var largest) == null && largest!.SemiMajorAxisKm == double.MaxValue &&
            OsculatingConics.FromElliptic(largest, 1, out var roundTrip) == null && roundTrip == last, "largest recoverable ellipse");
        Require(OsculatingConics.ToElliptic(last with { PeriapsisKm = Math.BitIncrement(last.PeriapsisKm) }, out var overflow)
            == ConicError.NumericalRange && overflow == null, "overflowing inverse semimajor axis");
    }

    private static void CheckReplay()
    {
        var request = new EulerToMatrix(CartesianAxis.X, CartesianAxis.Y, CartesianAxis.Z, new(-0.0, 0.2, 0.4));
        var replay = request.Evaluate().Replay!;
        var wire = System.Text.Json.JsonSerializer.Serialize(replay);
        var stored = System.Text.Json.JsonSerializer.Deserialize<UtilityReplay>(wire)!;
        Require(stored.Reproduce().Value is Matrix3d && stored.InputSha256 == replay.InputSha256 &&
            (stored with { Request = request with { Angles = request.Angles with { Left = 0.0 } } }).Reproduce().Error == "ReplayMismatch" &&
            (stored with { ExpectedOutputSha256 = new string('0', 64) }).Reproduce().Error == "ReplayMismatch" &&
            (stored with { AlgorithmVersion = "unknown" }).Reproduce().Error == "ReplayMismatch" &&
            (stored with { NumericRuntime = "unknown" }).Reproduce().Error == "ReplayMismatch", "utility replay input, output, algorithm and runtime");
    }

    private static void CheckUtc()
    {
        var kernel = LskChecks.Fixture();
        TimeValue Tdb(UtcLabel utc) => TimeConverter.Convert(TimeValue.FromUtc(utc), TimeScale.Tdb, kernel).Value!;
        var day = new DateOnly(2016, 12, 31);
        var et = Tdb(new(day, 23, 59, 59, 999_600_000));
        Require(UtcFormatting.Format(et, kernel, UtcDisplay.IsoCalendar, 3).Text == "2016-12-31T23:59:60.000", "round into leap");
        var leap = Tdb(new(day, 23, 59, 60, 999_600_000));
        Require(UtcFormatting.Format(leap, kernel, UtcDisplay.IsoDayOfYear, 3).Text == "2017-001T00:00:00.000", "round out of leap");
        Require(UtcFormatting.Picture(leap, kernel, "YYYY-DOY HR:MN:SC.### ::UTC").Text == "2016-366 23:59:60.999" &&
            UtcFormatting.Picture(leap, kernel, "YYYY-DOY HR:MN:SC.### ::RND").Text == "2017-001 00:00:00.000", "picture round/truncate");
        var noon = Tdb(new(day, 12, 0, 0));
        foreach (var (picture, expected) in new[]
        {
            ("YYYY' x '", "2016 x "), ("'  'YYYY'  'DD'  '", "  2016  31  "),
            ("'SC::RND' YYYY'::UTC'", "SC::RND 2016::UTC"), ("YYYY'\t '  ::UTC", "2016\t "),
            ("YYYY   ::UTC ''", "2016"), ("YYYY' x 'Z", "2016 x Z")
        })
            Require(UtcFormatting.Picture(noon, kernel, picture).Text == expected, $"UTC picture literal [{picture}]");

        foreach (var entry in kernel.Entries.Skip(1))
        {
            var next = entry.EffectiveDate;
            var leapDay = next.AddDays(-1);
            decimal midnight = next.DayNumber + 1721425.5m;
            foreach (var (label, offset) in new (UtcLabel, decimal)[]
            {
                (new(leapDay, 23, 59, 59, 750_000_000), -0.25m),
                (new(leapDay, 23, 59, 60), 0m), (new(leapDay, 23, 59, 60, 250_000_000), 0m),
                (new(leapDay, 23, 59, 60, 999_000_000), 0m),
                (new(next, 0, 0, 0), 0m), (new(next, 0, 0, 0, 250_000_000), 0.25m)
            })
            {
                var expected = FormattableString.Invariant($"JD {midnight + offset / 86400m:F6}");
                Require(UtcFormatting.Format(Tdb(label), kernel, UtcDisplay.JulianDate, 6).Text == expected,
                    $"Julian date at {label}");
            }
        }
        Require(UtcFormatting.Format(noon, kernel, UtcDisplay.JulianDate, 3).Text == "JD 2457754.000" &&
            UtcFormatting.Format(noon, kernel, UtcDisplay.Calendar, 0).Text == "2016 DEC 31 12:00:00" &&
            UtcFormatting.Format(noon, kernel, UtcDisplay.DayOfYear, 0).Text == "2016-366 // 12:00:00", "calendar, ordinal, JD");
        Require(UtcFormatting.Picture(noon, kernel, "SC ::TDB").Error == UtcFormatError.InvalidPicture &&
            UtcFormatting.Picture(noon, kernel, "YYYY ::UTC+3").Error == UtcFormatError.InvalidPicture &&
            UtcFormatting.Format(noon, null, UtcDisplay.Calendar, 3).ConversionError == TimeConversionError.MissingKernel &&
            UtcFormatting.Format(noon, kernel, UtcDisplay.Calendar, 13).Error == UtcFormatError.InvalidPrecision, "time format refusal");
        Console.WriteLine("PASS  five UTC formats, Gregorian UTC pictures, positive leap rounding, truncation and typed failures");
    }

    private static void CheckHistoricalUtilities()
    {
        // Output pins from the actual earlier CLIs: version 1 and the preceding rotation version 2 implementation.
        static UtilityResult Historical(UtilityRequest request, string version, string input, string output, LeapSecondsKernel? lsk = null)
        {
            var record = new UtilityReplay(1, version, PropagationReplay.CurrentRuntime, request,
                lsk == null ? null : TimeKernelPin.Capture(lsk), input, output);
            var result = record.Reproduce(lsk);
            Require(result.Replay == record && result.Error == null, $"historical {version} witness");
            Require((record with { ExpectedOutputSha256 = new string('0', 64) }).Reproduce(lsk).Error == "ReplayMismatch",
                $"altered historical {version} output");
            return result;
        }
        var oldMatrix = new Matrix3d(new(.7648421872844885, -.5046330500712651, -.4004521361232219),
            new(.2508701838500143, .8058495837463249, -.5363493257485601),
            new(.5933637833613874, .30976109044172556, .7429451443030055));
        Historical(new MatrixToEuler(CartesianAxis.X, CartesianAxis.Y, CartesianAxis.X, oldMatrix), "meridian-rotations/2",
            "BDEBD0E13804F0902940CA58F0AC4B84D65B2725764B2FEC2413F6760290B4E4", "6EE53F2CA26372E123650A1FB796090D7B6F239FD49CA4CE6423ACADA70BDBF3");
        Historical(new TwoVectorFrame(new(1, 2, 3), CartesianAxis.X, new(-2, 4, 1), CartesianAxis.Y), "meridian-rotations/2",
            "C247799037049AD99CA6E13A3856389BA69D2D438A59560698723E355BD5E0B3", "B3A6DCD2C543A2BD6B1931A7A49A0CFCC5875176A7FAA3148D65B76B2303372A");
        var xyx = new MatrixToEuler(CartesianAxis.X, CartesianAxis.Y, CartesianAxis.X,
            new(new(1, 8e-15, 0), new(0, .8775825618903728, .479425538604203), new(0, -.479425538604203, .8775825618903728)));
        var oldAngles = Historical(xyx, "meridian-rotations/1", "F9377898B85E1E6A37F364974EA19EDE8248E89BC43B1147BFF584EF0EFED388",
            "E9AA1156ABE3A2DD5FC60D3101916195B424F61C4A5D6705B052CD081D4796EA");
        var fixedAngles = RequireReconstruction(xyx.Matrix, xyx.A, xyx.B, xyx.C);
        Require(oldAngles.Value is EulerAngles historicalAngles && historicalAngles != fixedAngles &&
            MatrixError(xyx.Matrix, RotationGeometry.FromEuler(xyx.A, xyx.B, xyx.C, historicalAngles).Value!.Value) > 1,
            "historical XYX decomposition and corrected reconstruction");
        var vectors = new TwoVectorFrame(new(1, 1, 1), CartesianAxis.X, new(1.0000000000001, .9999999999998, 1), CartesianAxis.Y);
        var oldFrame = Historical(vectors, "meridian-rotations/1", "0895EB1C314189842A32C1C174E0A237E4A48BEC674CAA5F1B6E3864257A5ED4",
            "76032A77ED0DEBB630E23A64C7B33FDA9A0C300E563B9FFC202D0244D6C8E2A3");
        var newFrame = vectors.Evaluate();
        Require(newFrame.Replay?.AlgorithmVersion == "meridian-rotations/2" && !Equals(oldFrame.Value, newFrame.Value), "new frame version");

        var lsk = LskChecks.Fixture();
        var jd = new FormatEt(TimeValue.Uniform(TimeScale.Tdb, 536500868433929800, 987), UtcDisplay.JulianDate, 6);
        var oldJd = Historical(jd, "meridian-utc-format/1", "9DD5ABE5452FAD3C96BB362007B4C746C92C513C20DF10C55A97CD9EB161728D",
            "A3DE654DA29D3B87C2D4A3FA042A6A065052F2F6F9DA4BB4F406CD3EAFB86E06", lsk);
        var newJd = jd.Evaluate(lsk);
        Require(Equals(oldJd.Value, "JD 2457754.500003") && Equals(newJd.Value, "JD 2457754.500000") &&
            newJd.Replay?.AlgorithmVersion == "meridian-utc-format/2", "versioned Julian date");
        var pic = new FormatEt(TimeValue.Uniform(TimeScale.Tdb, 536457668183915317, 59), Picture: "YYYY' x '");
        var oldPic = Historical(pic, "meridian-utc-format/1", "D31A30170AD87D2D24A0F085F10A71B6E63A5AF1F7BA63201A18A4DA618CD323",
            "96F90648766D5D682611A26BC02E3F3A1E9D4C0C246A997B7854B50F4BD32AA8", lsk);
        Require(Equals(oldPic.Value, "2016 x") && Equals(pic.Evaluate(lsk).Value, "2016 x "), "versioned picture literal");
        var tiny = new EllipticToConic(new(3 * double.Epsilon, .5, .7, .8, .9, .4, 123), 398600.4418);
        var oldElements = Historical(tiny, "meridian-osculating-conics/1", "3AB75F063270AF2CD00A57BCB5D32337C4A15FC473C02618F2F834E8394461C8",
            "E4AA9DF5037F76A35A494A5B63A53633B17BBD45429F23FE84AC27EF1F341155");
        Require(oldElements.Value is ConicElements { PeriapsisKm: 2 * double.Epsilon } &&
            tiny.Evaluate().Error == "UnresolvedRoundTrip", "historical subnormal bridge");

        var elements = new ConicElements(1, .5625, Math.PI / 2, 0, 0, 0, 0, 1);
        var state = new CartesianState(new(1, 0, 0), new(0, 0, 1.25));
        var ellipse = new EllipticElements(16d / 7, .5625, Math.PI / 2, 0, 0, 0, 0);
        const string elementsDigest = "EC3D615E35405137C815C4D5EA29D188407E65B0AC65AB1D6F4954FE91D144AD";
        foreach (var (request, input, output) in new (ConicRequest, string, string)[]
        {
            (new ConicToState(elements), "023B9226285C794F6B56C92D2674F299D3346BF019F17E745A4B768F8F9A77EF",
                "A475003B38052CFBFB58A333C6F0A6F6F4B0266B1DA0458D8A7F8C0D2F8AF2AE"),
            (new StateToConic(state, 0, 1), "98E6512202EB4BEC394635104B8ABC026AEFCF10BF5D31F422B2D08018D59526", elementsDigest),
            (new ConicToElliptic(elements), "5565417E8B2DE75AD8858E29BFF62E94416CBA217D1C7311A9535A2F24AE63A7",
                "0ECE97A14C04429ADD332FD3426320C822ADD55F24B34B1868F64B52D7D0C00E"),
            (new EllipticToConic(ellipse, 1), "134CF483D5882E79D3806DB0B5046A5DBD678C15DEE756660A2E967B83E70204", elementsDigest)
        })
        {
            var old = Historical(request, "meridian-osculating-conics/1", input, output);
            var current = request.Evaluate();
            Require(current.Replay is { AlgorithmVersion: "meridian-osculating-conics/2" } record &&
                Equals(current.Value, old.Value) && record.ExpectedOutputSha256 == output &&
                record.Reproduce().Replay == record, $"both conic versions for {request.GetType().Name}");
        }
    }
}
