using System.Collections.Immutable;
using System.Diagnostics;
using SpiceNet.Core;
using SpiceNet.Cspice;

internal static class NativeReceptionBenchmark
{
    private sealed class Counted(ICspiceSpkProvider official) : ICspiceSpkProvider
    {
        public List<int> Sizes { get; } = [];
        public bool SupportsCorrection(SpkCorrection mode) => official.SupportsCorrection(mode);

        public CspiceSpkEvaluation Evaluate(ReadOnlySpan<byte> bytes, string digest, ImmutableArray<SpkQuery> queries,
            CancellationToken token)
        {
            Sizes.Add(queries.Length);
            // The calling kernel has already validated these snapshots (including the final batch).
            return official.EvaluateValidated(bytes, digest, queries, token);
        }
    }

    public static int Run(string path, string library, string[] counts)
    {
        if (counts.Length == 0) throw new ArgumentException("Supply at least one positive batch size.");
        byte[] bytes = File.ReadAllBytes(path);
        var kernel = SpkKernel.Open(bytes);
        var route = new OrbitalEngineOptions(OrbitalEngine.Cspice, OrbitalDispatch.Direct, 1, 32);
        var official = new CspiceSpkProvider(library);
        foreach (string value in counts)
        {
            int n = int.Parse(value);
            if (n <= 0) throw new ArgumentOutOfRangeException(nameof(counts));
            var samples = ImmutableArray.CreateBuilder<SpkQuery>(n);
            for (int i = 0; i < n; i++)
                samples.Add(new SpkQuery(90001, 90003, 1, -100 + 200d * i / Math.Max(1, n - 1))
                    { Correction = SpkCorrection.CNPlusS });
            var queries = samples.MoveToImmutable();
            var counted = new Counted(official);
            var timer = Stopwatch.StartNew();
            var result = kernel.EvaluateBatch(queries, route, counted, default);
            timer.Stop();
            if (!result.IsSuccess || result.Outputs.Length != n || counted.Sizes.Count is < 4 or > 8 ||
                counted.Sizes[0] != 2L * n || counted.Sizes[^2] != 2L * n || counted.Sizes[^1] != n)
                throw new InvalidOperationException("Unexpected number or size of native dispatches.");
            int[] indices = [0, n / 2, n - 1];
            var check = ((ICspiceSpkProvider)official).EvaluateValidated(bytes, kernel.Sha256,
                indices.Select(i => queries[i]).ToImmutableArray(), default);
            if (!check.States.SequenceEqual(indices.Select(i => result.Outputs[i])))
                throw new InvalidOperationException("Batched results differ from the direct N0067 reference.");
            Console.WriteLine($"states={n} elapsedSeconds={timer.Elapsed.TotalSeconds:F3} calls={counted.Sizes.Count} " +
                $"sizes={string.Join(',', counted.Sizes)} kernel={kernel.Sha256} library={check.Identity.LibrarySha256}");
        }
        return 0;
    }
}
