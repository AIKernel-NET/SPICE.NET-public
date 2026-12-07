using System.Text.Json;
using SpiceNet.Core;

internal static class PrecessionChecks
{
    public static void Run()
    {
        // SOFA pmat76 test at JD TT 2400000.5 + 50123.9999, also published by ERFA 2.0.1.
        long ns = (long)((50123.9999m - 51544.5m) * 86400m * 1_000_000_000m);
        var tt = TimeValue.Uniform(TimeScale.Tt, ns);
        var basis = new[] { new Vector3d(1, 0, 0), new Vector3d(0, 1, 0), new Vector3d(0, 0, 1) };
        // Each row below is one transformed basis vector (one column of the reference matrix).
        Vector3d[] reference =
        [
            new(0.9999995504328350733, -0.0008696632209485112192, -0.0003779153474950335077),
            new(0.0008696632209480960785, 0.9999996218428560614, -0.0000001643306746147366896),
            new(0.0003779153474959888345, -0.0000001643284776111886407, 0.9999999285899790119)
        ];
        for (int i = 0; i < basis.Length; i++)
        {
            var result = Precession1976.Transform(basis[i], tt, PrecessionDirection.J2000ToMod);
            var v = result.Position ?? throw new InvalidOperationException($"Precession: {result.Error}");
            double dx = Math.Abs(v.X - reference[i].X), dy = Math.Abs(v.Y - reference[i].Y), dz = Math.Abs(v.Z - reference[i].Z);
            Require(dx <= 1e-14 && dy <= 1e-14 && dz <= 1e-14, "published precession matrix");
            Console.WriteLine($"Precession Pmat76 column {i + 1} |dx,dy,dz|={dx:E3},{dy:E3},{dz:E3}");
        }

        var input = new Vector3d(8300, -4900, 660);
        double worst = 0;
        foreach (long time in new[] { -Precession1976.MaxAbsTtNanoseconds, 0L, ns, Precession1976.MaxAbsTtNanoseconds })
        {
            var epoch = TimeValue.Uniform(TimeScale.Tt, time);
            var forward = Precession1976.Transform(input, epoch, PrecessionDirection.J2000ToMod);
            var v = forward.Position!.Value;
            if (time == 0) Require(input == v, "J2000 identity");
            var back = Precession1976.Transform(v, epoch, PrecessionDirection.ModToJ2000).Position!.Value;
            double error = double.Hypot(double.Hypot(input.X - back.X, input.Y - back.Y), input.Z - back.Z);
            worst = Math.Max(worst, error);
            Require(error <= 1e-11, "position round trip");
        }

        var kernel = LskChecks.Fixture();
        var utc = TimeValue.FromUtc(new UtcLabel(new DateOnly(2017, 1, 1), 0, 0, 0, 1));
        var withKernel = Precession1976.Transform(input, utc, PrecessionDirection.J2000ToMod, kernel);
        var recorded = JsonSerializer.Deserialize<PrecessionReplay>(JsonSerializer.Serialize(withKernel.Replay))!;
        Require(recorded.Reproduce(kernel).Position == withKernel.Position && withKernel.Position.HasValue &&
            recorded.TimeKernel?.Sha256 == kernel.Sha256, "replay and linked LSK pin");
        Require(recorded.Reproduce().Error == PrecessionError.ReplayMismatch, "missing replay kernel");
        Require((recorded with { TtNanoseconds = recorded.TtNanoseconds + 1 }).Reproduce(kernel).Error
            == PrecessionError.ReplayMismatch, "epoch replay mismatch");
        var invalid = Precession1976.Transform(input, tt with { Nanoseconds = Precession1976.MaxAbsTtNanoseconds + 1 },
            PrecessionDirection.ModToJ2000);
        Require(invalid.Error == PrecessionError.OutsideModelRange && invalid.Position is null && invalid.Replay is null, "epoch limit");
        Require(Precession1976.Transform(new(double.NaN, 1, 2), tt, PrecessionDirection.J2000ToMod).Error ==
            PrecessionError.InvalidInput, "non-finite position");
        Require(Precession1976.Transform(input, utc, PrecessionDirection.J2000ToMod).TimeError == TimeConversionError.MissingKernel,
            "UTC without kernel");
        Console.WriteLine($"PASS  precession J2000 identity, inverse max |dr|={worst:E3} km, model limits and replay");
    }

    private static void Require(bool passed, string check)
    {
        if (!passed) throw new InvalidOperationException($"Precession check failed: {check}");
    }
}
