using System.Collections.Immutable;
using SpiceNet.Core;

internal static class OrbitalBenchmarkChecks
{
    internal static void Run()
    {
        // Thresholds at a trillion have exactly representable integer half-units.
        const double trillion = 1e12;
        foreach (int digits in new[] { 9, 10, 11, 12, 13 })
        {
            double upper = trillion + 0.5 * Math.Pow(10, 13 - digits);
            Require(OrbitalAgreement.Digits(trillion, upper) == digits, "inclusive half-unit boundary");
            Require(OrbitalAgreement.Digits(trillion, Math.BitIncrement(upper)) == digits - 1, "next representable value outside");
            Require(OrbitalAgreement.Digits(-trillion, -upper) == digits, "negative reference");
        }
        Require(OrbitalAgreement.Digits(0, -0d) == 17 && OrbitalAgreement.Digits(0, double.Epsilon) == 0
            && OrbitalAgreement.Digits(-1, 1) == 0 && OrbitalAgreement.Digits(double.Epsilon, 2 * double.Epsilon) == 0
            && OrbitalAgreement.Digits(double.MaxValue, Math.BitDecrement(double.MaxValue)) >= 15, "numeric extremes");

        var clean = MakeState(0);
        var negativeZero = clean with { PositionKm = new(-0d, 0, 0) };
        StateBitGate zero = OrbitalAgreement.CompareBits([clean], [negativeZero]);
        Require(!zero.Passed && zero.DifferentBits == 1 && zero.FirstFailedComponent == 0, "signed-zero bit");
        var changedVz = clean with { VelocityKmPerSecond = new(0, 0, 1) };
        Require(OrbitalAgreement.CompareBits([clean, clean], [clean, changedVz]) is
                { Passed: false, DifferentComponents: 1, FirstFailedRow: 1, FirstFailedComponent: 5 },
            "all six components and input order");
        foreach (double nonfinite in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            var invalid = MakeState(nonfinite);
            Require(OrbitalAgreement.CompareBits([invalid], [invalid]) is
                { Passed: false, DifferentBits: 0, NonfiniteComponents: 1 }, "identical nonfinite rejected");
            ExpectInvalid(() => OrbitalAgreement.ComparePrecision([clean], [invalid]));
        }
        ExpectInvalid(() => OrbitalAgreement.CompareBits([clean], []));
        ExpectInvalid(() => OrbitalAgreement.ComparePrecision([], []));
        var common = Enumerable.Repeat(MakeState(trillion), 100).ToImmutableArray();
        var changed = common.SetItem(0, MakeState(-trillion));
        for (int i = 1; i < 7; i++) changed = changed.SetItem(i, MakeState(trillion + 5000));
        var summary = OrbitalAgreement.ComparePrecision(common, changed);
        Require(summary is { Components: 600, MinimumDigits: 0, P01Digits: 9, MedianDigits: 17,
            MeetsMinimumNine: false, MeetsTargetTwelve: false }, "component-weighted nearest ranks");
        var threshold = OrbitalAgreement.ComparePrecision([MakeState(trillion)], [MakeState(trillion + 5000)]);
        Require(threshold.MeetsMinimumNine && !threshold.MeetsTargetTwelve, "minimum and target reported separately");

        var workload = new PlanetaryBenchmarkWorkload(40 * 32 + 1);
        var gates = OrbitalBenchmark.DeterminismGate(workload.Evaluate);
        Require(gates.Select(x => x.Degree).SequenceEqual(new[] { 1, 2, 4, 40 }) &&
            gates.All(x => x.Gate.Passed && x.Gate.ComparedComponents == 6L * workload.Times.Length),
            "planetary Direct/Chunked smoke regression");
        Console.WriteLine("PASS  six-component orbital determinism, 1/2/4/40 worker ceilings, significant-digit and quantile boundaries");
    }

    private static SpkState MakeState(double x) => new(new(x, 0, 0), new(0, 0, 0));

    private static void ExpectInvalid(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Malformed orbital state batches were accepted.");
    }

    private static void Require(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException($"Orbital benchmark check failed: {label}.");
    }
}
