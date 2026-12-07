using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using SpiceNet.Core;

internal static class NutationSeriesBenchmark
{
    private const int Samples = 193, Warmup = 3, Repetitions = 15;
    private static readonly Vector3d Position = new(2751, -1395, 6200);
    private static readonly NutationDirection Direction = NutationDirection.ModToTod;
    private static readonly long[] Epochs = Enumerable.Range(-96, Samples)
        .Select(index => index * 315_576_000_000_000L).ToArray();
    private static readonly TimeValue[] Times = Epochs.Select(ns => TimeValue.Uniform(TimeScale.Tt, ns)).ToArray();

    internal static int Run(string mode, string outputFile)
    {
        if (mode is not ("baseline" or "compare")) throw new ArgumentException("Expected baseline or compare mode.");
        var table = NutationChecks.Fixture();
        NutationResult[] Reference() => Times.Select(tt => Nutation1980.Transform(Position, tt, Direction, table)).ToArray();
        var startedUtc = DateTimeOffset.UtcNow;
        var reference = Reference();
        var directTime = Measure("Meridian", "Direct", 1, Reference, reference);
        var measurements = new List<NutationTiming> { directTime };
        var directChunkedGates = new List<object>();
        var throughputRatios = new List<object>();
        object? precision = null;
        bool passed = true;
        if (mode == "compare")
        {
            NutationResult[] Candidate(bool parallel, int degree) =>
                NutationFixedReduction.Evaluate(Times, Position, Direction, table, parallel, degree);
            var direct = Candidate(false, 1);
            var accuracy = Agreement(reference, direct);
            passed = accuracy.Minimum >= 9;
            precision = new { components = Samples * 8, minimumDigits = accuracy.Minimum, p01Digits = accuracy.P01,
                medianDigits = accuracy.Median, meetsNine = passed, meetsTwelve = accuracy.Minimum >= 12 };
            for (int i = 0; i < direct.Length; i++)
            {
                var replay = direct[i].Replay!;
                var expected = reference[i].Replay! with
                {
                    Model = NutationFixedReduction.Model,
                    ExpectedOutputSha256 = ReplayOutputHash.Position(direct[i].Position!.Value)
                };
                if (replay != expected || replay.Reproduce(table).Error != NutationError.ReplayMismatch)
                    throw new InvalidDataException("The diagnostic candidate did not preserve its distinct provenance.");
            }
            var fixedTime = Measure("Geodesic-diagnostic", "Direct", 1, () => Candidate(false, 1), direct);
            measurements.Add(fixedTime);
            AddRatio("Direct", 1, directTime, fixedTime);
            foreach (int degree in new[] { 1, 2, 4, 40 })
            {
                var comparison = Agreement(direct, Candidate(true, degree));
                directChunkedGates.Add(new { degree, components = Samples * 8, differentBits = comparison.DifferentBits });
                passed &= comparison.DifferentBits == 0;
                NutationResult[] MeridianParallel()
                {
                    var rows = new NutationResult[Times.Length];
                    Parallel.For(0, Times.Length, new ParallelOptions { MaxDegreeOfParallelism = degree },
                        i => rows[i] = Nutation1980.Transform(Position, Times[i], Direction, table));
                    return rows;
                }
                var meridian = Measure("Meridian", "IndependentEpochs", degree, MeridianParallel, reference);
                var geodesic = Measure("Geodesic-diagnostic", "FixedTermChunks", degree, () => Candidate(true, degree), direct);
                measurements.Add(meridian);
                measurements.Add(geodesic);
                AddRatio("Parallel", degree, meridian, geodesic);
            }
        }
        Write(outputFile, new { schema = "spice.nutation-series.v1", mode, startedUtc, endedUtc = DateTimeOffset.UtcNow,
            conditions = Conditions(), measurements, directChunkedGates, precision, throughputRatios,
            physicalMemoryBandwidth = (double?)null, numericalGatesPassed = passed });
        return passed ? 0 : 1;

        void AddRatio(string schedule, int degree, NutationTiming meridian, NutationTiming candidate)
            => throughputRatios.Add(new { schedule, degree, candidateOverMeridian = candidate.EpochsPerSecond / meridian.EpochsPerSecond });
    }

    private static object Conditions()
    {
        var encoded = new byte[Epochs.Length * sizeof(long)];
        for (int i = 0; i < Epochs.Length; i++)
            BinaryPrimitives.WriteInt64LittleEndian(encoded.AsSpan(i * sizeof(long)), Epochs[i]);
        return new { operation = Nutation1980.AlgorithmVersion, candidateAlgorithm = NutationFixedReduction.Model,
            direction = Direction.ToString(),
            positionKm = Position, frame = "MOD to TOD", epochScale = "TT nanoseconds from J2000",
            firstEpochNs = Epochs[0], lastEpochNs = Epochs[^1], epochStepNs = Epochs[1] - Epochs[0],
            epochSha256 = Convert.ToHexStringLower(SHA256.HashData(encoded)),
            Nutation1980Table.Id, Nutation1980Table.Version, Nutation1980Table.Sha256, Nutation1980Table.TermCount,
            samples = Samples, warmup = Warmup, repetitions = Repetitions, logicalTermWidth = NutationFixedReduction.Width,
            os = RuntimeInformation.OSDescription, runtime = RuntimeInformation.FrameworkDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(), processorCount = Environment.ProcessorCount,
            cpu = CpuModel(), stopwatchFrequency = Stopwatch.Frequency,
            outputComponents = new[] { "positionX", "positionY", "positionZ", "longitude", "obliquity",
                "meanObliquity", "geometricEquinox", "equationOfEquinoxes1994" } };
    }

    private static string? CpuModel()
    {
        if (OperatingSystem.IsWindows())
            return Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0",
                "ProcessorNameString", null)?.ToString()?.Trim();
        if (OperatingSystem.IsLinux() && File.Exists("/proc/cpuinfo"))
            return File.ReadLines("/proc/cpuinfo").FirstOrDefault(line => line.StartsWith("model name", StringComparison.Ordinal))
                ?.Split(':', 2)[1].Trim();
        return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
    }

    private static (long DifferentBits, int Minimum, int P01, int Median) Agreement(NutationResult[] expected, NutationResult[] actual)
    {
        if (expected.Length != actual.Length || expected.Length != Samples) throw new InvalidDataException("Wrong epoch count.");
        long bits = 0;
        var digits = new List<int>(Samples * 8);
        for (int i = 0; i < actual.Length; i++)
        {
            double[] left = Components(expected[i]), right = Components(actual[i]);
            for (int k = 0; k < left.Length; k++)
            {
                bits += System.Numerics.BitOperations.PopCount(BitConverter.DoubleToUInt64Bits(left[k]) ^
                    BitConverter.DoubleToUInt64Bits(right[k]));
                digits.Add(OrbitalAgreement.Digits(left[k], right[k]));
            }
        }
        digits.Sort();
        return (bits, digits[0], digits[(digits.Count + 99) / 100 - 1], digits[(digits.Count + 1) / 2 - 1]);
    }

    private static double[] Components(NutationResult result)
    {
        if (!result.IsSuccess || result.Angles is not { } a || result.Position is not { } p || result.Replay is null)
            throw new InvalidDataException($"Incomplete nutation: {result.Error}");
        return [p.X, p.Y, p.Z, a.LongitudeRad, a.ObliquityRad, a.MeanObliquityRad, a.GeometricEquinoxRad,
            a.EquationOfEquinoxes1994Rad];
    }

    private sealed record NutationTiming(string Engine, string Dispatch, int Degree, long[] Ticks,
        long[] ProcessAllocatedBytes, double P50Milliseconds, double P99Milliseconds, double EpochsPerSecond);

    private static NutationTiming Measure(string engine, string dispatch, int degree, Func<NutationResult[]> run, NutationResult[] expected)
    {
        for (int i = 0; i < Warmup; i++) _ = run();
        long[] ticks = new long[Repetitions], allocations = new long[Repetitions];
        for (int i = 0; i < ticks.Length; i++)
        {
            long before = GC.GetTotalAllocatedBytes(precise: true);
            long start = Stopwatch.GetTimestamp();
            var result = run();
            ticks[i] = Stopwatch.GetTimestamp() - start;
            allocations[i] = GC.GetTotalAllocatedBytes(precise: true) - before;
            if (ticks[i] <= 0 || Agreement(expected, result).DifferentBits != 0)
                throw new InvalidDataException("The timed result was unstable.");
        }
        var sorted = ticks.Order().ToArray();
        return new(engine, dispatch, degree, ticks, allocations,
            Stopwatch.GetElapsedTime(0, sorted[Repetitions / 2]).TotalMilliseconds,
            Stopwatch.GetElapsedTime(0, sorted[^1]).TotalMilliseconds,
            (double)Samples * Repetitions * Stopwatch.Frequency / ticks.Sum());
    }

    private static void Write(string outputFile, object report)
    {
        string path = Path.GetFullPath(outputFile);
        string temporary = Path.Combine(Path.GetDirectoryName(path)!, $".nutation-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, report, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
            File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }
}
