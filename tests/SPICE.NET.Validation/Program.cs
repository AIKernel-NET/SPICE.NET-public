using System.Globalization;
using SpiceNet.Core;

internal static class Program
{
    private static readonly SolverSettings Settings = new(1e-12, 64);
    private static readonly EllipticElements Ellipse = new(12_000, 0.42,
        Math.Atan2(12, 5), Math.Atan2(4, 3), Math.Atan2(3, 4), -0.4, 20);

    private static async Task<int> Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            if (args is ["--native-reception-benchmark", var spk, var library, .. var counts])
                return NativeReceptionBenchmark.Run(spk, library, counts);
            if (args is ["--nutation-series-benchmark", var mode, var output])
                return NutationSeriesBenchmark.Run(mode, output);
            if (args is ["--de440s-benchmark", .. var benchmarkArguments])
                return OrbitalBenchmark.Run(benchmarkArguments);
            if (args is ["--spk-route-timing", var kernelPath, var baselineCore, var timingOutput, var phase])
                return SpkRouteTiming.Run(kernelPath, baselineCore, timingOutput, phase);
            if (args is ["--write-large-db-replay-fixture", var directory])
            {
                await LargeDbReplayFixture.WriteAsync(directory);
                return 0;
            }
            AssetChecks.Run();
            if (args is ["--iau-oracle", var pck, var matrices])
            {
                IauOracle.Compare(pck, matrices);
                return 0;
            }
            if (args is ["--spk-oracle", var kernel, var reference])
            {
                SpkOracle.Compare(kernel, reference);
                return 0;
            }
            LskChecks.Run();
            TextKernelChecks.Run();
            await TextKernelDbChecks.RunAsync();
            TimeChecks.Run();
            PrecessionChecks.Run();
            NutationChecks.Run();
            HistoricalRotationChecks.Run();
            TimeWindowChecks.Run();
            EarthOrientationChecks.Run();
            FrameChainChecks.Run();
            PointCoordinateChecks.Run();
            GroupOneChecks.Run();
            BatchChecks.Run();
            OrbitalDispatchChecks.Run();
            OrbitalBenchmarkChecks.Run();
            FrameChecks.Run();
            SpkChecks.Run();
            GroupThreeChecks.Run();
            await HistoryChecks.RunAsync();
            await KernelStoreChecks.RunAsync();
            await DbSetChecks.RunAsync();
            await LoaderChecks.RunAsync();
            TleChecks.Run();
            Sgp4ReferenceChecks.Run();
            var gravity = AssetChecks.RegisterFixture("398600.4418", -100_000, 100_000);
            CheckEllipse(gravity);
            CheckPublishedReference();
            CheckReproducibility(gravity);
            CheckFailures(gravity);
            Console.WriteLine("All checks passed.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FAIL  {ex}");
            return 1;
        }
    }

    private static void CheckEllipse(GravityAsset gravity)
    {
        var elements = Ellipse;
        double a = elements.SemiMajorAxisKm;
        double e = elements.Eccentricity;
        double mu = gravity.Km3PerSecond2;
        double meanMotion = Math.Sqrt(mu / (a * a * a));
        // The chosen Euler angles give these exact rational periapsis and transverse unit axes.
        // Form the reference from specified eccentric anomalies, without solving Kepler's equation.
        var p = new Vector3d(96.0 / 325, 253.0 / 325, 180.0 / 325);
        var q = new Vector3d(-197.0 / 325, -96.0 / 325, 240.0 / 325);
        var pole = new Vector3d(48.0 / 65, -36.0 / 65, 5.0 / 13);
        double axisRatio = Math.Sqrt(1 - e * e);
        double energy = -mu / (2 * a);
        double h = Math.Sqrt(mu * a * (1 - e * e));
        var expectedMomentum = new Vector3d(h * pole.X, h * pole.Y, h * pole.Z);
        foreach (double eccentricAnomaly in new[] { -1.31, 0.0, 1.63, Math.PI, 2 * Math.PI + 0.7 })
        {
            double sin = Math.Sin(eccentricAnomaly);
            double cos = Math.Cos(eccentricAnomaly);
            double time = elements.EpochTdbSeconds + (eccentricAnomaly - e * sin - elements.MeanAnomalyRad) / meanMotion;
            double speedScale = a * meanMotion / (1 - e * cos);
            var expectedPosition = Combine(p, a * (cos - e), q, a * axisRatio * sin);
            var expectedVelocity = Combine(p, -speedScale * sin, q, speedScale * axisRatio * cos);
            var result = Propagate(elements, time, gravity);
            var (r, v) = result.State!;
            double dr = Distance(r, expectedPosition);
            double dv = Distance(v, expectedVelocity);
            double energyError = Math.Abs(Dot(v, v) / 2 - mu / Math.Sqrt(Dot(r, r)) - energy);
            double momentumError = Distance(Cross(r, v), expectedMomentum);
            Console.WriteLine($"Ellipse E={eccentricAnomaly,8:F4} rad  |dr|={dr:E3} km  |dv|={dv:E3} km/s  " +
                $"|dEnergy|={energyError:E3} km2/s2  |dh|={momentumError:E3} km2/s");
            Within(dr, 1e-7, "analytical position");
            Within(dv, 1e-10, "analytical velocity");
            Within(energyError, 1e-10, "specific orbital energy");
            Within(momentumError, 1e-6, "specific angular momentum vector");
        }
    }

    private static void CheckPublishedReference()
    {
        // JPL NAIF CSPICE prop2b_c, example 1, version 1.1.1. The hash covers the GM literal only.
        var source = new Uri("https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/prop2b_c.html");
        const string digest = "BE3F8CF65805331B95C727EC31DBFFD952DAC7C3996F6E540438146B7FEE6A74";
        var status = GravityAsset.Load("earth-gm-prop2b-example-1", "1.1.1", source, digest,
            0, 1e10, "3.9860043543609598E+05"u8, out var gravity);
        Require(status == GravityAssetStatus.Success && gravity?.Sha256 == digest, $"reference GM load returned {status}");
        const double radius = 1e8;
        double speed = Math.Sqrt(gravity!.Km3PerSecond2 / radius);
        double halfPeriod = Math.PI * radius / speed;
        // NAIF's initial state lies in the yz plane. The ascending node is +y and the
        // initial radius and velocity point along (0,+1,+1) and (0,-1,+1), respectively.
        var elements = new EllipticElements(radius, 0, Math.PI / 2, Math.PI / 2, 0, Math.PI / 4, 0);
        var result = Propagate(elements, halfPeriod, gravity, new(1e-14, 64));
        double[] expected = [-0.00000, -70710678.11865, -70710678.11865, 0.00000, 0.04464, -0.04464];
        double[] actual = Components(result.State!);
        string[] labels = ["x", "y", "z", "vx", "vy", "vz"];
        Console.WriteLine("NAIF CSPICE prop2b_c published half-period state (5 decimals)");
        for (int i = 0; i < actual.Length; ++i)
        {
            string unit = i < 3 ? "km" : "km/s";
            double error = Math.Abs(actual[i] - expected[i]);
            Console.WriteLine($"  {labels[i],2}  reference={expected[i],16:F5}  actual={actual[i],24:G17}  |delta|={error:E4} {unit}");
            Within(error, 0.5e-5, $"NAIF {labels[i]} ({unit})");
        }
    }

    private static void CheckReproducibility(GravityAsset gravity)
    {
        var orbits = Enumerable.Range(0, 24).Select(i => Ellipse with
        {
            SemiMajorAxisKm = 8_000 + 173 * i,
            Eccentricity = i / 32.0,
            MeanAnomalyRad = 0.17 * i
        }).ToArray();
        var sequential = orbits.Select(orbit => Propagate(orbit, 3000, gravity)).ToArray();
        Parallel.For(0, orbits.Length, new ParallelOptions { MaxDegreeOfParallelism = 4 }, k =>
        {
            int i = orbits.Length - 1 - k;
            var parallel = Propagate(orbits[i], 3000, gravity);
            CheckIdentical(sequential[i], parallel, $"parallel object {i}");
            var replay = sequential[i].Replay!;
            Require(replay.Gravity.Sha256 == gravity.Sha256 && replay.Settings == Settings &&
                replay.Elements == orbits[i] && replay.TargetTdbSeconds == 3000, "incomplete replay inputs");
            CheckIdentical(sequential[i], replay.Reproduce(), $"replay object {i}");
        });
        var first = sequential[0].Replay!;
        ExpectFailure((first with { AlgorithmVersion = "unknown" }).Reproduce(), PropagationError.ReplayEnvironmentMismatch);
        ExpectFailure((first with { NumericRuntime = "different" }).Reproduce(), PropagationError.ReplayEnvironmentMismatch);
        Console.WriteLine($"PASS  replay and reverse-order parallel propagation for {orbits.Length} objects (bitwise states)");
    }

    private static void CheckFailures(GravityAsset gravity)
    {
        double last = gravity.ValidThroughTdbSeconds;
        Propagate(Ellipse with { EpochTdbSeconds = last }, last, gravity);
        ExpectFailure(TwoBodyPropagator.Propagate(Ellipse, Math.BitIncrement(last), gravity, Settings), PropagationError.OutsideCoverage);
        ExpectFailure(TwoBodyPropagator.Propagate(Ellipse with { EpochTdbSeconds = Math.BitDecrement(gravity.ValidFromTdbSeconds) },
            0, gravity, Settings), PropagationError.OutsideCoverage);
        ExpectFailure(TwoBodyPropagator.Propagate(Ellipse with { Eccentricity = 1 }, 0, gravity, Settings), PropagationError.UnsupportedOrbit);
        ExpectFailure(TwoBodyPropagator.Propagate(Ellipse with { InclinationRad = double.NaN }, 0, gravity, Settings), PropagationError.InvalidInput);
        ExpectFailure(TwoBodyPropagator.Propagate(Ellipse, double.PositiveInfinity, gravity, Settings), PropagationError.InvalidInput);
        ExpectFailure(TwoBodyPropagator.Propagate(Ellipse, 100, gravity, new(double.NaN, 64)), PropagationError.InvalidSettings);
        ExpectFailure(TwoBodyPropagator.Propagate(Ellipse, 100, gravity, new(1e-12, 1)), PropagationError.IterationLimit);
        ExpectFailure(TwoBodyPropagator.Propagate(Ellipse, 100, gravity, new(1e-20, 64)), PropagationError.UnattainableTolerance);
        ExpectFailure(TwoBodyPropagator.Propagate(Ellipse with { SemiMajorAxisKm = double.MaxValue }, 100, gravity, Settings), PropagationError.NumericalRange);
        var estimates = Propagate(Ellipse, 100, gravity).Diagnostics!;
        double positionLimit = estimates.EstimatedPositionErrorKm;
        double velocityLimit = estimates.EstimatedVelocityErrorKmPerSecond;
        Propagate(Ellipse, 100, gravity, new(1e-12, 64, positionLimit, velocityLimit));
        ExpectFailure(TwoBodyPropagator.Propagate(Ellipse, 100, gravity, new(1e-12, 64, Math.BitDecrement(positionLimit))),
            PropagationError.ErrorBudgetExceeded);
        ExpectFailure(TwoBodyPropagator.Propagate(Ellipse, 100, gravity, new(1e-12, 64, null, Math.BitDecrement(velocityLimit))),
            PropagationError.ErrorBudgetExceeded);
        ExpectFailure(TwoBodyPropagator.Propagate(Ellipse, 100, gravity, new(1e-12, 64, -1)), PropagationError.InvalidSettings);
        Console.WriteLine("PASS  coverage endpoints, unsupported orbit, nonfinite inputs, numerical range, tolerance, iteration and Cartesian error limits");
    }

    private static PropagationResult Propagate(EllipticElements orbit, double time, GravityAsset gravity, SolverSettings? settings = null)
    {
        var result = TwoBodyPropagator.Propagate(orbit, time, gravity, settings ?? Settings);
        Require(result.IsSuccess && result.State is not null && result.Replay is not null, $"propagation failed at {time:R} s: {result.Error}");
        var diagnostics = result.Diagnostics ?? throw new InvalidOperationException("Missing diagnostics.");
        Within(diagnostics.EstimatedAnomalyErrorRad, (settings ?? Settings).AnomalyToleranceRad, "reported anomaly error");
        Require(double.IsFinite(diagnostics.EstimatedPositionErrorKm) && diagnostics.EstimatedPositionErrorKm >= 0 &&
            double.IsFinite(diagnostics.EstimatedVelocityErrorKmPerSecond) && diagnostics.EstimatedVelocityErrorKmPerSecond >= 0,
            "invalid Cartesian error estimates");
        return result;
    }

    private static void CheckIdentical(PropagationResult expected, PropagationResult actual, string check)
    {
        Require(actual.IsSuccess && actual.State is not null, $"{check} failed: {actual.Error}");
        var left = Components(expected.State!).Select(BitConverter.DoubleToInt64Bits);
        var right = Components(actual.State!).Select(BitConverter.DoubleToInt64Bits);
        Require(left.SequenceEqual(right) && actual.Diagnostics == expected.Diagnostics, $"{check} differs from sequential result");
    }

    private static void ExpectFailure(PropagationResult result, PropagationError error) =>
        Require(!result.IsSuccess && result.Error == error && result.State is null && result.Replay is null,
            $"expected failure {error} with no state or replay, got {result.Error?.ToString() ?? "success"}");

    private static double[] Components(CartesianState state) =>
        [state.PositionKm.X, state.PositionKm.Y, state.PositionKm.Z,
         state.VelocityKmPerSecond.X, state.VelocityKmPerSecond.Y, state.VelocityKmPerSecond.Z];

    private static Vector3d Combine(Vector3d p, double a, Vector3d q, double b) =>
        new(a * p.X + b * q.X, a * p.Y + b * q.Y, a * p.Z + b * q.Z);

    private static double Dot(Vector3d a, Vector3d b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    private static double Distance(Vector3d a, Vector3d b)
    {
        var difference = new Vector3d(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        return Math.Sqrt(Dot(difference, difference));
    }

    private static Vector3d Cross(Vector3d a, Vector3d b) =>
        new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

    private static void Within(double error, double limit, string name) =>
        Require(error >= 0 && error <= limit, $"{name}: error {error:G17} exceeds tolerance {limit:G17}");

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
