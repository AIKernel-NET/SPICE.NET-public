using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using SpiceNet.Core;

internal sealed class PlanetaryBenchmarkWorkload
{
    internal EllipticElements Elements { get; } = new(149_600_000, 0.0167, 0.031, 0.73, 1.12, 0.3, 0);
    internal SolverSettings Settings { get; } = new(1e-13, 64);
    internal GravityAsset Gravity { get; } = AssetChecks.RegisterFixture("132712440018", -32_000_000, 32_000_000);
    internal ImmutableArray<double> Times { get; }

    internal PlanetaryBenchmarkWorkload(int count)
    {
        // This synthetic planet-sized ellipse spans one year at fixed TDB sample points.
        Times = Enumerable.Range(0, count).Select(i => 31_557_600d * i / (count - 1)).ToImmutableArray();
    }

    private SpkState Compute(double tdb)
    {
        var result = TwoBodyPropagator.Propagate(Elements, tdb, Gravity, Settings);
        var state = result.State ?? throw new InvalidOperationException($"Two-body failure at TDB {tdb:R}: {result.Error}.");
        return new(state.PositionKm, state.VelocityKmPerSecond);
    }

    internal ImmutableArray<SpkState> Evaluate(OrbitalEngineOptions options)
    {
        var result = OrbitalBatchEngine.Evaluate(Times, Compute, options);
        if (!result.IsSuccess || result.FallbackCount != 0)
            throw new InvalidOperationException($"Unexpected batch failure or fallback: {result.ConditionViolation}.");
        return result.Outputs;
    }

}

internal sealed record OrbitalTiming(string Engine, string Dispatch, int Degree, double ThroughputStatesPerSecond,
    double BatchLatencyP50Milliseconds, double BatchLatencyP99Milliseconds, long TotalProcessGcAllocatedBytes,
    double MeanProcessGcAllocatedBytesPerBatch, double LogicalInputReadAndStateWriteBytesPerSecond,
    long[] ElapsedTicks, long[] ProcessGcAllocatedBytes);

internal static class OrbitalBenchmark
{
    internal static int Run(string[] arguments)
    {
        if (arguments.Length is not (1 or 3))
            throw new ArgumentException("Use --de440s-benchmark <de440s.bsp> [<warmups> <repetitions>]. Defaults: 3 and 101.");
        int warmup = arguments.Length == 3 ? Parse(arguments[1], 0, 10_000) : 3;
        int repetitions = arguments.Length == 3 ? Parse(arguments[2], 2, 10_000) : 101;
        return Compare(new De440sWorkload(arguments[0]), warmup, repetitions);
    }

    private const int DefaultChunkSize = 32;
    internal static readonly ImmutableArray<int> WorkerDegrees = [1, 2, 4, 40];
    private static readonly object Bandwidth = new { available = false, bytesPerSecond = (double?)null,
        reason = "This runner has no hardware DRAM-traffic counter. Logical payload counts comprise three 32-bit NAIF identifiers, one binary64 epoch and six output binary64 components per state. These are semantic input/output bytes; cache, coefficient and DRAM traffic are unmeasured." };

    private static int Parse(string text, int minimum, int maximum) =>
        int.TryParse(text, System.Globalization.NumberStyles.None, null, out int value) && value >= minimum && value <= maximum
            ? value : throw new ArgumentException($"Expected an integer from {minimum} to {maximum}.");

    private static void Emit(object result) => Console.WriteLine(JsonSerializer.Serialize(result,
        new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

    internal static ImmutableArray<(int Degree, StateBitGate Gate)> DeterminismGate(Func<OrbitalEngineOptions, ImmutableArray<SpkState>> evaluate)
    {
        var direct = evaluate(new(OrbitalEngine.Geodesic, OrbitalDispatch.Direct, 1, DefaultChunkSize));
        return WorkerDegrees.Select(degree =>
        {
            var states = evaluate(new(OrbitalEngine.Geodesic, OrbitalDispatch.Chunked, degree, DefaultChunkSize));
            return (degree, OrbitalAgreement.CompareBits(direct, states));
        }).ToImmutableArray();
    }

    private static int Compare(De440sWorkload workload, int warmup, int repetitions)
    {
        var conditions = workload.Conditions(warmup, repetitions, DefaultChunkSize);
        var gates = DeterminismGate(workload.Evaluate);
        var stage1 = gates.Select(x => new { maxDegreeOfParallelism = x.Degree, x.Gate }).ToArray();
        if (gates.Any(x => !x.Gate.Passed))
        {
            Emit(new { schema = "spice.net.orbital-engine-benchmark.v1", conditions, stage1, stage2 = (object?)null });
            return 1;
        }

        int count = workload.StateCount;
        var baseOptions = new OrbitalEngineOptions(OrbitalEngine.Meridian, OrbitalDispatch.Direct, 1, DefaultChunkSize);
        var reference = workload.Evaluate(baseOptions);
        var baseline = Measure("Meridian", "Direct", 1, count, warmup, repetitions, () => workload.Evaluate(baseOptions), reference);
        var comparisons = new List<object>();
        bool passed = true;
        foreach (var options in WorkerDegrees.Select(d => new OrbitalEngineOptions(OrbitalEngine.Geodesic,
                     OrbitalDispatch.Chunked, d, DefaultChunkSize)).Prepend(baseOptions with { Engine = OrbitalEngine.Geodesic }))
        {
            var capture = workload.Evaluate(options);
            var precision = OrbitalAgreement.ComparePrecision(reference, capture);
            passed &= precision.MeetsMinimumNine;
            var geodesic = Measure("Geodesic", options.Dispatch.ToString(), options.MaxDegreeOfParallelism,
                count, warmup, repetitions, () => workload.Evaluate(options), capture);
            comparisons.Add(new { geodesic, precision,
                throughputRatioGeodesicOverMeridianDirect = geodesic.ThroughputStatesPerSecond / baseline.ThroughputStatesPerSecond,
                batchLatencyP50DifferenceMilliseconds = geodesic.BatchLatencyP50Milliseconds - baseline.BatchLatencyP50Milliseconds,
                batchLatencyP99DifferenceMilliseconds = geodesic.BatchLatencyP99Milliseconds - baseline.BatchLatencyP99Milliseconds,
                allocatedDifferenceBytesPerBatch = geodesic.MeanProcessGcAllocatedBytesPerBatch - baseline.MeanProcessGcAllocatedBytesPerBatch,
                logicalPayloadBandwidthDifferenceBytesPerSecond = geodesic.LogicalInputReadAndStateWriteBytesPerSecond -
                    baseline.LogicalInputReadAndStateWriteBytesPerSecond });
        }
        Emit(new { schema = "spice.net.orbital-engine-benchmark.v1", mode = "de440s-earth-moon", conditions, stage1,
            stage2 = new { passed, baseline, comparisons, physicalMemoryBandwidth = Bandwidth,
                significantDigits = "Nearest-rank P01 and P50 across the six components of both body directions at every epoch. Half a unit at each decimal place of the reference; exact finite matches capped at 17. Signed zeros numerically equal.",
                protocol = "One process, sequential series in report order, warmups per series after untimed gate evaluations. Every measured state is checked against its capture outside the timed and allocation intervals. Worker degrees are scheduler ceilings. Raw ticks and process-wide GC allocations cover each measured call." } });
        return passed ? 0 : 1;
    }

    private static OrbitalTiming Measure(string engine, string dispatch, int degree, int count, int warmup, int repetitions,
        Func<ImmutableArray<SpkState>> evaluate, ImmutableArray<SpkState> expected = default)
    {
        for (int i = 0; i < warmup; i++) VerifySize(evaluate(), count);
        var ticks = new long[repetitions];
        var allocated = new long[repetitions];
        for (int i = 0; i < repetitions; i++)
        {
            long before = GC.GetTotalAllocatedBytes(precise: true);
            long start = Stopwatch.GetTimestamp();
            var states = evaluate();
            ticks[i] = Stopwatch.GetTimestamp() - start;
            allocated[i] = GC.GetTotalAllocatedBytes(precise: true) - before;
            VerifySize(states, count);
            if (ticks[i] <= 0) throw new InvalidOperationException("Timer did not advance.");
            if (expected.IsDefault) expected = states;
            if (!OrbitalAgreement.CompareBits(expected, states).Passed)
                throw new InvalidDataException($"Nonfinite or changed {engine}/{dispatch} result in measurement {i + 1}.");
        }
        long[] sorted = ticks.Order().ToArray();
        double throughput = count * (double)repetitions * Stopwatch.Frequency / ticks.Sum(t => (double)t);
        long totalAllocated = allocated.Sum();
        return new(engine, dispatch, degree, throughput, Milliseconds(50), Milliseconds(99), totalAllocated,
            (double)totalAllocated / repetitions, throughput * De440sWorkload.LogicalPayloadBytesPerState, ticks, allocated);

        double Milliseconds(int percentile) => sorted[((percentile * repetitions + 99) / 100) - 1] * (1000d / Stopwatch.Frequency);
    }

    private static void VerifySize(ImmutableArray<SpkState> states, int count)
    {
        if (states.IsDefault || states.Length != count) throw new InvalidOperationException("Incomplete timed state batch.");
    }
}
