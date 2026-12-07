using System.Text.Json;
using SpiceNet.Core;

internal static class NutationChecks
{
    private static TimeValue MjdTt(decimal mjd) =>
        TimeValue.Uniform(TimeScale.Tt, (long)((mjd - 51544.5m) * 86400m * 1000000000m));

    internal static Nutation1980Table Fixture()
    {
        using var stream = typeof(NutationChecks).Assembly.GetManifestResourceStream("fixtures.iers-1996-tab5.1.txt")
            ?? throw new InvalidOperationException("Missing IERS fixture.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        var bytes = memory.ToArray();
        var status = Nutation1980Table.Load(bytes, out var table);
        Require(status == NutationTableStatus.Success && table is not null, "verified 106-term table");
        bytes[^1] ^= 1;
        Require(Nutation1980Table.Load(bytes, out _) == NutationTableStatus.HashMismatch, "tampered table");
        Require(Nutation1980Table.Load(bytes.AsSpan(0, 42), out _) == NutationTableStatus.UnexpectedSize, "truncated table");
        return table!;
    }

    public static void Run()
    {
        var table = Fixture();
        var epoch = MjdTt(53736m);
        var x = new Vector3d(1, 0, 0);
        var n = Nutation1980.Transform(x, epoch, NutationDirection.ModToTod, table);
        var a = n.Angles ?? throw new InvalidOperationException($"Nutation: {n.Error}");
        const double expectedPsi = -0.9643658353226563966e-5, expectedEps = 0.4060051006879713322e-4;
        double psiError = Math.Abs(a.LongitudeRad - expectedPsi), epsError = Math.Abs(a.ObliquityRad - expectedEps);
        var eq = Nutation1980.Transform(x, MjdTt(41234m), NutationDirection.TodToTeme, table).Angles!;
        double eqError = Math.Abs(eq.EquationOfEquinoxes1994Rad - 0.5357758254609256894e-4);
        Console.WriteLine($"Nutation |dpsi,deps,eqeq94|={psiError:E3},{epsError:E3},{eqError:E3} rad");
        Require(psiError <= 1e-13 && epsError <= 1e-13 && eqError <= 1e-17, "SOFA/ERFA Nut80 and Eqeq94");

        Vector3d[] basis = [x, new(0, 1, 0), new(0, 0, 1)];
        Vector3d[] columns =
        [
            new(0.9999999999534999268, -0.8847780042583435924e-5, -0.3836265729708478796e-5),
            new(0.8847935789636432161e-5, 0.9999999991366569963, 0.4060049308612638555e-4),
            new(0.3835906502164019142e-5, -0.4060052702727130809e-4, 0.9999999991684415129)
        ];
        for (int i = 0; i < basis.Length; i++)
        {
            var actual = Nutation1980.Transform(basis[i], epoch, NutationDirection.ModToTod, table).Position!.Value;
            Vector3d v = columns[i];
            double dx = Math.Abs(actual.X - v.X), dy = Math.Abs(actual.Y - v.Y), dz = Math.Abs(actual.Z - v.Z);
            Console.WriteLine($"Nutm80 column {i + 1} |dx,dy,dz|={dx:E3},{dy:E3},{dz:E3}");
            Require(dx < 1e-12 && dy < 1e-12 && dz < 1e-12, "SOFA/ERFA Nutm80 matrix");
        }

        // Vallado Appendix C eq. C-1: TOD coordinates have right ascension TEME RA + geometric EqE.
        // Evaluate on the TEME zero-meridian direction using the independently published nut80 Δψ.
        double t = (53736.0 - 51544.5) / 36525;
        double mean = (84381.448 - 46.8150 * t - 0.00059 * t * t + 0.001813 * t * t * t) * (Math.PI / 648000);
        double expectedRa = expectedPsi * Math.Cos(mean);
        var tod = Nutation1980.Transform(x, epoch, NutationDirection.TemeToTod, table).Position!.Value;
        double raError = Math.Abs(Math.Atan2(tod.Y, tod.X) - expectedRa);
        Require(raError < 1e-15 && tod.Z == 0 && Math.Abs(expectedRa - a.EquationOfEquinoxes1994Rad) > 1e-11,
            "TEME geometric sign and convention");
        Console.WriteLine($"TEME zero-meridian to TOD |dRA|={raError:E3} rad");

        var v0 = new Vector3d(2751, -1395, 6200);
        var kernel = LskChecks.Fixture();
        var utc = TimeValue.FromUtc(new UtcLabel(new DateOnly(2016, 12, 31), 23, 59, 60));
        var fwd = Nutation1980.Transform(v0, utc, NutationDirection.ModToTod, table, kernel);
        var back = Nutation1980.Transform(fwd.Position!.Value, utc, NutationDirection.TodToMod, table, kernel).Position!.Value;
        var teme = Nutation1980.Transform(fwd.Position.Value, utc, NutationDirection.TodToTeme, table, kernel).Position!.Value;
        var restored = Nutation1980.Transform(teme, utc, NutationDirection.TemeToTod, table, kernel).Position!.Value;
        Require(Distance(back, v0) < 1e-11 && Distance(restored, fwd.Position.Value) < 1e-11, "inverse rotations");
        var replay = JsonSerializer.Deserialize<NutationReplay>(JsonSerializer.Serialize(fwd.Replay))!;
        Require(replay.Reproduce(table, kernel).Position == fwd.Position && replay.TableSha256 == Nutation1980Table.Sha256,
            "JSON replay");
        Require((replay with { TableSha256 = "changed" }).Reproduce(table, kernel).Error == NutationError.ReplayMismatch,
            "pinned table mismatch");
        Require(replay.SchemaVersion == 2 && replay.ExpectedOutputSha256 is { Length: 64 }, "final position SHA-256");
        foreach (string? changed in new[] { null, new string('0', 64) })
        {
            var rejected = (replay with { ExpectedOutputSha256 = changed }).Reproduce(table, kernel);
            Require(rejected.Error == NutationError.ReplayMismatch && rejected.Position is null && rejected.Replay is null,
                "reject missing or changed output hash");
        }
        foreach (long edge in new[] { -Precession1976.MaxAbsTtNanoseconds, Precession1976.MaxAbsTtNanoseconds })
        {
            var at = Nutation1980.Transform(x, TimeValue.Uniform(TimeScale.Tt, edge), NutationDirection.ModToTod, table);
            var beyond = Nutation1980.Transform(x, TimeValue.Uniform(TimeScale.Tt, edge + Math.Sign(edge)),
                NutationDirection.ModToTod, table);
            Require(at.IsSuccess && beyond.Error == NutationError.OutsideModelRange && beyond.Position is null,
                "inclusive TT model limits");
        }
        Require(Nutation1980.Transform(x, epoch, NutationDirection.ModToTod, null).Error == NutationError.MissingTable &&
            Nutation1980.Transform(x, TimeValue.Uniform(TimeScale.Tt, long.MinValue), NutationDirection.ModToTod, table).Error ==
                NutationError.OutsideModelRange, "fail closed");
    }

    private static double Distance(Vector3d a, Vector3d b) =>
        double.Hypot(double.Hypot(a.X - b.X, a.Y - b.Y), a.Z - b.Z);

    private static void Require(bool passed, string check)
    {
        if (!passed) throw new InvalidOperationException($"Nutation check failed: {check}");
    }
}
